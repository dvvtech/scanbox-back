using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Scanbox.Api.DAL;
using Scanbox.Api.Models;
using Scanbox.Api.Services;

namespace Scanbox.Api;

public static class DeviceWebSocketEndpoint
{
    private static readonly ConcurrentDictionary<string, Peer> Devices = new();
    private static readonly ConcurrentDictionary<string, ConcurrentDictionary<Guid, Peer>> Browsers = new();
    private static readonly ConcurrentDictionary<string, TagScanCandidate> TagScanCandidates = new();
    private static readonly ConcurrentDictionary<string, FailureWindow> PairingFailures = new();
    private static readonly JsonSerializerOptions DeviceCommandJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private static readonly TimeSpan PairingFailureWindow = TimeSpan.FromMinutes(5);
    private const int MaxPairingFailures = 5;
    private const int MaxDeviceNameLength = 40;
    private const int DefaultScanDurationSeconds = 5;
    private const int MinScanDurationSeconds = 3;
    private const int MaxScanDurationSeconds = 20;

    public static async Task HandleAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        string role = context.Request.Query["role"].ToString().Trim().ToLowerInvariant();
        string mac = NormalizeMac(context.Request.Query["mac"].ToString());
        string token = NormalizeToken(context.Request.Query["token"].ToString());
        if (mac.Length == 0 || token.Length == 0 || (role != "device" && role != "web"))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsync("Expected role=device|web, a valid mac, and a 5-digit pairing code.");
            return;
        }

        if (role == "web" && !IsAllowedBrowserOrigin(context.Request.Headers["Origin"].ToString()))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync();
        var peer = new Peer(socket, token);
        CancellationToken cancellationToken = context.RequestAborted;
        IDeviceStateRepository deviceStateRepository = context.RequestServices.GetRequiredService<IDeviceStateRepository>();
        ISchoolDataStore schoolData = context.RequestServices.GetRequiredService<ISchoolDataStore>();

        if (role == "device")
        {
            Peer? previous = Devices.AddOrUpdate(mac, peer, (_, _) => peer);
            if (!ReferenceEquals(previous, peer))
            {
                Console.WriteLine("[WS] Replaced existing device connection for " + mac);
                await CloseQuietlyAsync(previous);
            }

            Console.WriteLine("[WS] Device connected: " + mac);
            await SendDeviceStatusToBrowsersAsync(mac, token, true, cancellationToken);
            await PersistAsync(
                () => deviceStateRepository.RegisterConnectionAsync(mac, token, cancellationToken),
                "register device connection",
                mac,
                cancellationToken);
        }
        else
        {
            ConcurrentDictionary<Guid, Peer> peers = Browsers.GetOrAdd(mac, _ => new ConcurrentDictionary<Guid, Peer>());
            peers[peer.Id] = peer;
            Console.WriteLine("[WS] Browser connected for device: " + mac);
            bool hasLiveDevice = Devices.TryGetValue(mac, out Peer? device)
                && device.Socket.State == WebSocketState.Open;
            bool online = hasLiveDevice && TokensMatch(device!.Token, token);
            await peer.SendTextAsync(JsonSerializer.Serialize(new
            {
                type = "deviceStatus",
                online
            }), cancellationToken);
            var subjects = schoolData.Subjects;
            await peer.SendTextAsync(JsonSerializer.Serialize(new
            {
                type = "subjects",
                subjects = subjects.Select(subject => new
                {
                    id = subject.Id,
                    name = subject.Name,
                    names = new { ru = subject.Name, en = subject.NameEn }
                })
            }), cancellationToken);
            DeviceState? storedDevice = await LoadDeviceStateAsync(deviceStateRepository, mac, cancellationToken);
            bool storedTokenMatches = storedDevice is not null && TokensMatch(storedDevice.PairingCode, token);
            string className = storedTokenMatches ? storedDevice!.ClassName : string.Empty;
            string deviceName = storedTokenMatches ? storedDevice!.DeviceName : string.Empty;
            int scanDuration = storedTokenMatches ? storedDevice!.ScanDurationSeconds : DefaultScanDurationSeconds;

            await peer.SendTextAsync(JsonSerializer.Serialize(new { type = "deviceClass", className }), cancellationToken);
            await peer.SendTextAsync(JsonSerializer.Serialize(new { type = "deviceName", name = deviceName }), cancellationToken);
            await peer.SendTextAsync(JsonSerializer.Serialize(new { type = "scanDuration", seconds = scanDuration }), cancellationToken);
            await SendClassScheduleAsync(peer, schoolData, className, cancellationToken);
            if (storedTokenMatches)
            {
                await peer.SendTextAsync(BuildTagMappingsMessage(storedDevice!.TagMappings), cancellationToken);
            }
        }

        try
        {
            while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
            {
                string? message = await ReceiveTextAsync(socket, cancellationToken);
                if (message is null) break;

                if (role == "device")
                {
                    Console.WriteLine("[WS] Device " + mac + " sent: " + message);
                    if (TryReadTagScanResult(message, out int scanSubjectId, out bool scanSucceeded, out string scannedRfidTag))
                    {
                        if (scanSucceeded && scanSubjectId > 0 && scannedRfidTag.Length > 0)
                        {
                            TagScanCandidates[mac] = new TagScanCandidate(token, scanSubjectId, scannedRfidTag);
                        }
                        else
                        {
                            TagScanCandidates.TryRemove(mac, out _);
                        }
                    }

                    if (!IsRetiredDeviceMessage(message))
                    {
                        await BroadcastToBrowsersAsync(mac, token, message, cancellationToken);
                    }
                }
                else
                {
                    await HandleBrowserMessageAsync(
                        mac,
                        token,
                        peer,
                        message,
                        deviceStateRepository,
                        schoolData,
                        cancellationToken);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (WebSocketException ex)
        {
            Console.WriteLine("[WS] " + role + " connection ended for " + mac + ": " + ex.Message);
        }
        finally
        {
            if (role == "device")
            {
                if (((ICollection<KeyValuePair<string, Peer>>)Devices).Remove(new KeyValuePair<string, Peer>(mac, peer)))
                {
                    Console.WriteLine("[WS] Device disconnected: " + mac);
                    TagScanCandidates.TryRemove(mac, out _);
                    await SendDeviceStatusToBrowsersAsync(mac, token, false, CancellationToken.None);
                }
            }
            else if (Browsers.TryGetValue(mac, out ConcurrentDictionary<Guid, Peer>? peers))
            {
                peers.TryRemove(peer.Id, out _);
                if (peers.IsEmpty)
                {
                    ((ICollection<KeyValuePair<string, ConcurrentDictionary<Guid, Peer>>>)Browsers)
                        .Remove(new KeyValuePair<string, ConcurrentDictionary<Guid, Peer>>(mac, peers));
                }
                Console.WriteLine("[WS] Browser disconnected for device: " + mac);
            }

            await CloseQuietlyAsync(peer);
        }
    }

    private static async Task HandleBrowserMessageAsync(
        string mac,
        string token,
        Peer browser,
        string message,
        IDeviceStateRepository deviceStateRepository,
        ISchoolDataStore schoolData,
        CancellationToken cancellationToken)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(message);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("type", out JsonElement typeElement)
                || typeElement.ValueKind != JsonValueKind.String)
            {
                await SendUnsupportedCommandAsync(browser, cancellationToken);
                return;
            }

            string commandType = typeElement.GetString() ?? string.Empty;
            bool isScan = commandType == "scan";
            bool isScheduleScan = commandType == "scanSchedule";
            bool isTagScan = commandType == "scanTag";
            bool isMappingConfirm = commandType == "confirmTagMapping";
            bool isMappingDelete = commandType == "deleteTagMapping";
            bool isWifiReset = commandType == "resetWifi";
            bool isClassChange = commandType == "setClass";
            bool isDeviceNameChange = commandType == "setDeviceName";
            bool isScanDurationChange = commandType == "setScanDuration";
            if (!isScan && !isScheduleScan && !isTagScan && !isMappingConfirm && !isMappingDelete && !isWifiReset && !isClassChange && !isDeviceNameChange && !isScanDurationChange)
            {
                await SendUnsupportedCommandAsync(browser, cancellationToken);
                return;
            }

            int subjectId = 0;
            int scanDurationSeconds = 0;
            string rfidTag = string.Empty;
            string className = string.Empty;
            string deviceName = string.Empty;
            if (isClassChange
                && (!root.TryGetProperty("className", out JsonElement classElement)
                    || classElement.ValueKind != JsonValueKind.String
                    || !IsValidSchoolClass(classElement.GetString() ?? string.Empty)))
            {
                await browser.SendTextAsync(JsonSerializer.Serialize(new
                {
                    type = "error",
                    message = "Выберите класс 8А, 8Б или 8В."
                }), cancellationToken);
                return;
            }
            if (isClassChange) className = root.GetProperty("className").GetString()!;
            if (isDeviceNameChange)
            {
                if (!root.TryGetProperty("name", out JsonElement nameElement)
                    || nameElement.ValueKind != JsonValueKind.String)
                {
                    await browser.SendTextAsync(JsonSerializer.Serialize(new
                    {
                        type = "error",
                        message = "Введите имя устройства."
                    }), cancellationToken);
                    return;
                }
                deviceName = (nameElement.GetString() ?? string.Empty).Trim();
                if (deviceName.Length > MaxDeviceNameLength)
                {
                    await browser.SendTextAsync(JsonSerializer.Serialize(new
                    {
                        type = "error",
                        message = "Имя устройства должно быть не длиннее 40 символов."
                    }), cancellationToken);
                    return;
                }
            }
            if (isScanDurationChange
                && (!root.TryGetProperty("seconds", out JsonElement durationElement)
                    || !durationElement.TryGetInt32(out scanDurationSeconds)
                    || scanDurationSeconds < MinScanDurationSeconds
                    || scanDurationSeconds > MaxScanDurationSeconds))
            {
                await browser.SendTextAsync(JsonSerializer.Serialize(new
                {
                    type = "error",
                    message = "Длительность сканирования должна быть от 3 до 20 секунд."
                }), cancellationToken);
                return;
            }
            if ((isTagScan || isMappingConfirm || isMappingDelete)
                && (!root.TryGetProperty("subjectId", out JsonElement subjectIdElement)
                    || !subjectIdElement.TryGetInt32(out subjectId)
                    || subjectId <= 0))
            {
                await browser.SendTextAsync(JsonSerializer.Serialize(new
                {
                    type = "error",
                    message = "Для RFID-команды требуется корректный subjectId."
                }), cancellationToken);
                return;
            }

            if (isMappingConfirm
                && (!root.TryGetProperty("rfidTag", out JsonElement tagElement)
                    || tagElement.ValueKind != JsonValueKind.String
                    || !Regex.IsMatch(tagElement.GetString() ?? string.Empty, "^(?:[0-9A-Fa-f]{2}){1,31}$")))
            {
                await browser.SendTextAsync(JsonSerializer.Serialize(new
                {
                    type = "error",
                    message = "Для подтверждения требуется корректный EPC метки."
                }), cancellationToken);
                return;
            }
            if (isMappingConfirm) rfidTag = root.GetProperty("rfidTag").GetString()!.ToUpperInvariant();

            string requestId = root.TryGetProperty("requestId", out JsonElement id)
                ? id.GetString() ?? Guid.NewGuid().ToString("N")
                : Guid.NewGuid().ToString("N");

            if (IsPairingLocked(mac))
            {
                await browser.SendTextAsync(JsonSerializer.Serialize(new
                {
                    type = "error",
                    message = "Слишком много неверных кодов. Попробуйте ещё раз через 5 минут."
                }), cancellationToken);
                return;
            }

            bool hasLiveDevice = Devices.TryGetValue(mac, out Peer? device)
                && device.Socket.State == WebSocketState.Open;
            bool liveTokenMatches = hasLiveDevice && TokensMatch(device!.Token, token);
            DeviceState? storedDevice = await LoadDeviceStateAsync(deviceStateRepository, mac, cancellationToken);
            bool storedTokenMatches = storedDevice is not null && TokensMatch(storedDevice.PairingCode, token);
            if (!liveTokenMatches && !storedTokenMatches)
            {
                RecordPairingFailure(mac);
                await browser.SendTextAsync(JsonSerializer.Serialize(new
                {
                    type = "error",
                    message = "Код сопряжения не подходит к этому устройству."
                }), cancellationToken);
                return;
            }

            ClearPairingFailures(mac);

            if (isClassChange)
            {
                try
                {
                    await deviceStateRepository.SaveClassNameAsync(mac, token, className, cancellationToken);
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[DB] Failed to save device class for " + mac + ": " + ex.Message);
                    await browser.SendTextAsync(JsonSerializer.Serialize(new
                    {
                        type = "deviceClassUpdateFailed",
                        message = "Не удалось сохранить класс в базе данных."
                    }), cancellationToken);
                    return;
                }

                await BroadcastToBrowsersAsync(
                    mac,
                    token,
                    JsonSerializer.Serialize(new { type = "deviceClass", className, updated = true }, DeviceCommandJsonOptions),
                    cancellationToken);
                await SendClassScheduleToBrowsersAsync(mac, token, schoolData, className, cancellationToken);
                Console.WriteLine("[WS] Class saved in DB for " + mac + ": " + (className.Length == 0 ? "not set" : className) + ".");
                return;
            }

            if (isDeviceNameChange)
            {
                try
                {
                    await deviceStateRepository.SaveDeviceNameAsync(mac, token, deviceName, cancellationToken);
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[DB] Failed to save device name for " + mac + ": " + ex.Message);
                    await browser.SendTextAsync(JsonSerializer.Serialize(new
                    {
                        type = "deviceNameUpdateFailed",
                        message = "Не удалось сохранить имя устройства в базе данных."
                    }), cancellationToken);
                    return;
                }

                await BroadcastToBrowsersAsync(
                    mac,
                    token,
                    JsonSerializer.Serialize(new { type = "deviceName", name = deviceName, updated = true }, DeviceCommandJsonOptions),
                    cancellationToken);
                Console.WriteLine("[WS] Device name saved in DB for " + mac + ": " + (deviceName.Length == 0 ? "not set" : deviceName) + ".");
                return;
            }

            if (isScanDurationChange)
            {
                try
                {
                    await deviceStateRepository.SaveScanDurationSecondsAsync(mac, token, scanDurationSeconds, cancellationToken);
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[DB] Failed to save scan duration for " + mac + ": " + ex.Message);
                    await browser.SendTextAsync(JsonSerializer.Serialize(new
                    {
                        type = "scanDurationUpdateFailed",
                        message = "Не удалось сохранить длительность сканирования в базе данных."
                    }), cancellationToken);
                    return;
                }

                await BroadcastToBrowsersAsync(
                    mac,
                    token,
                    JsonSerializer.Serialize(new { type = "scanDuration", seconds = scanDurationSeconds, updated = true }),
                    cancellationToken);
                Console.WriteLine("[WS] Scan duration saved in DB for " + mac + ": " + scanDurationSeconds + " s.");
                return;
            }

            if (isMappingDelete)
            {
                bool removed;
                try
                {
                    removed = await deviceStateRepository.DeleteTagMappingAsync(mac, token, subjectId, cancellationToken);
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[DB] Failed to delete tag mapping for " + mac + ": " + ex.Message);
                    await browser.SendTextAsync(JsonSerializer.Serialize(new
                    {
                        type = "tagMappingDeleted",
                        subjectId,
                        success = false,
                        message = "Не удалось удалить привязку из базы данных."
                    }), cancellationToken);
                    return;
                }

                await browser.SendTextAsync(JsonSerializer.Serialize(new
                {
                    type = "tagMappingDeleted",
                    subjectId,
                    success = removed
                }), cancellationToken);
                if (removed)
                {
                    await SendTagMappingsToBrowsersAsync(mac, token, deviceStateRepository, cancellationToken);
                }
                Console.WriteLine("[WS] RFID mapping delete for subject " + subjectId + ": " + (removed ? "removed" : "not found") + ".");
                return;
            }

            if (isMappingConfirm)
            {
                bool isCandidate = TagScanCandidates.TryGetValue(mac, out TagScanCandidate? candidate)
                    && candidate is not null
                    && TokensMatch(candidate.Token, token)
                    && candidate.SubjectId == subjectId
                    && string.Equals(candidate.RfidTag, rfidTag, StringComparison.OrdinalIgnoreCase);
                if (!isCandidate)
                {
                    await browser.SendTextAsync(JsonSerializer.Serialize(new
                    {
                        type = "tagMappingSaved",
                        subjectId,
                        success = false,
                        message = "Сначала отсканируйте метку."
                    }), cancellationToken);
                    return;
                }

                TagMappingSaveResult result;
                try
                {
                    result = await deviceStateRepository.SaveTagMappingAsync(mac, token, subjectId, rfidTag, cancellationToken);
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[DB] Failed to save tag mapping for " + mac + ": " + ex.Message);
                    await browser.SendTextAsync(JsonSerializer.Serialize(new
                    {
                        type = "tagMappingSaved",
                        subjectId,
                        success = false,
                        message = "Не удалось сохранить привязку в базе данных."
                    }), cancellationToken);
                    return;
                }

                TagScanCandidates.TryRemove(mac, out _);
                if (result.Saved)
                {
                    await BroadcastToBrowsersAsync(
                        mac,
                        token,
                        JsonSerializer.Serialize(new { type = "tagMappingSaved", subjectId, success = true }),
                        cancellationToken);
                    await SendTagMappingsToBrowsersAsync(mac, token, deviceStateRepository, cancellationToken);
                }
                else
                {
                    await browser.SendTextAsync(JsonSerializer.Serialize(new
                    {
                        type = "tagMappingSaved",
                        subjectId,
                        success = false,
                        reason = "tagAlreadyBound",
                        existingSubjectId = result.ExistingSubjectId
                    }), cancellationToken);
                }

                Console.WriteLine("[WS] RFID mapping save for subject " + subjectId + ": " + (result.Saved ? "saved" : "rejected") + ".");
                return;
            }

            if (!hasLiveDevice)
            {
                await browser.SendTextAsync(JsonSerializer.Serialize(new
                {
                    type = "deviceOffline",
                    mac
                }), cancellationToken);
                return;
            }

            if (!liveTokenMatches)
            {
                RecordPairingFailure(mac);
                await browser.SendTextAsync(JsonSerializer.Serialize(new
                {
                    type = "error",
                    message = "Код сопряжения не подходит к этому устройству."
                }), cancellationToken);
                return;
            }

            if (isTagScan)
            {
                TagScanCandidates.TryRemove(mac, out _);
            }

            string command = commandType switch
            {
                "scan" => JsonSerializer.Serialize(new { type = "scan", requestId }),
                "scanSchedule" => JsonSerializer.Serialize(new
                {
                    type = "scanSchedule",
                    seconds = storedTokenMatches ? storedDevice!.ScanDurationSeconds : DefaultScanDurationSeconds
                }),
                "scanTag" => JsonSerializer.Serialize(new { type = "scanTag", subjectId }),
                "resetWifi" => JsonSerializer.Serialize(new { type = "resetWifi" }),
                _ => throw new InvalidOperationException("Unsupported command.")
            };
            await device!.SendTextAsync(command, cancellationToken);

            if (isScan)
            {
                await browser.SendTextAsync(JsonSerializer.Serialize(new { type = "scanQueued", requestId }), cancellationToken);
            }
            else if (isScheduleScan)
            {
                await browser.SendTextAsync(JsonSerializer.Serialize(new
                {
                    type = "scheduleScanQueued",
                    seconds = storedTokenMatches ? storedDevice!.ScanDurationSeconds : DefaultScanDurationSeconds
                }), cancellationToken);
            }
            else if (isTagScan)
            {
                await browser.SendTextAsync(JsonSerializer.Serialize(new { type = "tagScanQueued", subjectId }), cancellationToken);
            }
            else
            {
                await browser.SendTextAsync(JsonSerializer.Serialize(new { type = "wifiResetQueued" }), cancellationToken);
            }

            Console.WriteLine("[WS] " + commandType + " routed to " + mac + " for subject " + subjectId + ".");
        }
        catch (JsonException)
        {
            await browser.SendTextAsync(JsonSerializer.Serialize(new
            {
                type = "error",
                message = "Invalid JSON message."
            }), cancellationToken);
        }
    }

    private static Task SendUnsupportedCommandAsync(Peer browser, CancellationToken cancellationToken) =>
        browser.SendTextAsync(JsonSerializer.Serialize(new
        {
            type = "error",
            message = "Unsupported command."
        }), cancellationToken);

    private static string BuildTagMappingsMessage(IReadOnlyList<RfidTagMapping> mappings)
    {
        return JsonSerializer.Serialize(new
        {
            type = "tagMappings",
            mappings = mappings.Select(mapping => new
            {
                subjectId = mapping.SubjectId,
                rfidTag = mapping.RfidTag
            })
        });
    }

    private static async Task SendTagMappingsToBrowsersAsync(
        string mac,
        string token,
        IDeviceStateRepository deviceStateRepository,
        CancellationToken cancellationToken)
    {
        DeviceState? storedDevice = await LoadDeviceStateAsync(deviceStateRepository, mac, cancellationToken);
        if (storedDevice is null || !TokensMatch(storedDevice.PairingCode, token)) return;

        await BroadcastToBrowsersAsync(
            mac,
            token,
            BuildTagMappingsMessage(storedDevice.TagMappings),
            cancellationToken);
    }

    private static async Task<DeviceState?> LoadDeviceStateAsync(
        IDeviceStateRepository repository,
        string mac,
        CancellationToken cancellationToken)
    {
        try
        {
            return await repository.GetAsync(mac, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            Console.WriteLine("[DB] Failed to load device " + mac + ": " + ex.Message);
            return null;
        }
    }

    private static async Task PersistAsync(
        Func<Task> action,
        string operation,
        string mac,
        CancellationToken cancellationToken)
    {
        try
        {
            await action();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Console.WriteLine("[DB] Failed to " + operation + " for " + mac + ": " + ex.Message);
        }
    }

    private static bool IsValidSchoolClass(string className) =>
        className.Length == 0 || className is "8А" or "8Б" or "8В";

    private static bool TryReadTagScanResult(
        string message,
        out int subjectId,
        out bool success,
        out string rfidTag)
    {
        subjectId = 0;
        success = false;
        rfidTag = string.Empty;
        try
        {
            using JsonDocument document = JsonDocument.Parse(message);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("type", out JsonElement typeElement)
                || typeElement.ValueKind != JsonValueKind.String
                || typeElement.GetString() != "tagScanResult"
                || !root.TryGetProperty("subjectId", out JsonElement subjectIdElement)
                || !subjectIdElement.TryGetInt32(out subjectId)
                || subjectId <= 0)
            {
                return false;
            }

            if (root.TryGetProperty("success", out JsonElement successElement)
                && successElement.ValueKind == JsonValueKind.True
                && root.TryGetProperty("rfidTag", out JsonElement tagElement)
                && tagElement.ValueKind == JsonValueKind.String)
            {
                string tag = (tagElement.GetString() ?? string.Empty).ToUpperInvariant();
                if (Regex.IsMatch(tag, "^(?:[0-9A-F]{2}){1,31}$"))
                {
                    rfidTag = tag;
                    success = true;
                }
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsRetiredDeviceMessage(string message)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(message);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("type", out JsonElement typeElement)
                || typeElement.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            return typeElement.GetString() is "tagMappings" or "deviceClass" or "deviceName" or "scanDuration";
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static async Task SendClassScheduleAsync(
        Peer browser,
        ISchoolDataStore schoolData,
        string className,
        CancellationToken cancellationToken)
    {
        ClassSchedule? classSchedule = className.Length == 0 ? null : schoolData.GetSchedule(className);
        object? schedule = classSchedule is null ? null : new
        {
            className = classSchedule.ClassName,
            days = classSchedule.Days.Select(day => new
            {
                dayOfWeek = day.DayOfWeek,
                dayName = day.DayName,
                lessons = day.Lessons.Select(lesson => new
                {
                    lessonNumber = lesson.LessonNumber,
                    subjectId = lesson.SubjectId
                })
            })
        };

        await browser.SendTextAsync(JsonSerializer.Serialize(new { type = "classSchedule", schedule }), cancellationToken);
    }

    private static async Task SendClassScheduleToBrowsersAsync(
        string mac,
        string deviceToken,
        ISchoolDataStore schoolData,
        string className,
        CancellationToken cancellationToken)
    {
        if (!Browsers.TryGetValue(mac, out ConcurrentDictionary<Guid, Peer>? peers)) return;

        foreach (Peer browser in peers.Values)
        {
            if (!TokensMatch(deviceToken, browser.Token)) continue;
            try
            {
                await SendClassScheduleAsync(browser, schoolData, className, cancellationToken);
            }
            catch (WebSocketException)
            {
            }
        }
    }

    private static async Task BroadcastToBrowsersAsync(string mac, string deviceToken, string message, CancellationToken cancellationToken)
    {
        if (!Browsers.TryGetValue(mac, out ConcurrentDictionary<Guid, Peer>? peers)) return;

        foreach (Peer browser in peers.Values)
        {
            if (!TokensMatch(deviceToken, browser.Token)) continue;
            try
            {
                await browser.SendTextAsync(message, cancellationToken);
            }
            catch (WebSocketException)
            {
            }
        }
    }

    private static Task SendDeviceStatusToBrowsersAsync(string mac, string deviceToken, bool online, CancellationToken cancellationToken)
    {
        string message = JsonSerializer.Serialize(new
        {
            type = "deviceStatus",
            online
        });
        return BroadcastToBrowsersAsync(mac, deviceToken, message, cancellationToken);
    }

    private static async Task<string?> ReceiveTextAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[2048];
        using var message = new MemoryStream();

        while (true)
        {
            WebSocketReceiveResult result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            if (result.MessageType != WebSocketMessageType.Text) return null;

            message.Write(buffer, 0, result.Count);
            if (message.Length > 8192) return null;
            if (result.EndOfMessage) break;
        }

        return Encoding.UTF8.GetString(message.ToArray());
    }

    private static bool IsPairingLocked(string mac)
    {
        return PairingFailures.TryGetValue(mac, out FailureWindow? window)
            && window.IsLocked(DateTimeOffset.UtcNow);
    }

    private static void RecordPairingFailure(string mac)
    {
        PairingFailures.GetOrAdd(mac, _ => new FailureWindow()).Record(DateTimeOffset.UtcNow);
    }

    private static void ClearPairingFailures(string mac)
    {
        if (PairingFailures.TryGetValue(mac, out FailureWindow? window))
        {
            window.Clear();
        }
    }

    private sealed class FailureWindow
    {
        private readonly object _sync = new();
        private readonly Queue<DateTimeOffset> _failures = new();

        public void Record(DateTimeOffset now)
        {
            lock (_sync)
            {
                RemoveExpired(now);
                _failures.Enqueue(now);
            }
        }

        public bool IsLocked(DateTimeOffset now)
        {
            lock (_sync)
            {
                RemoveExpired(now);
                return _failures.Count >= MaxPairingFailures;
            }
        }

        public void Clear()
        {
            lock (_sync)
            {
                _failures.Clear();
            }
        }

        private void RemoveExpired(DateTimeOffset now)
        {
            while (_failures.Count > 0 && now - _failures.Peek() >= PairingFailureWindow)
            {
                _failures.Dequeue();
            }
        }
    }

    private static string NormalizeMac(string value)
    {
        string normalized = value.Trim().Replace('-', ':').ToUpperInvariant();
        return Regex.IsMatch(normalized, "^([0-9A-F]{2}:){5}[0-9A-F]{2}$") ? normalized : string.Empty;
    }

    private static string NormalizeToken(string value)
    {
        string normalized = value.Trim().ToUpperInvariant();
        return Regex.IsMatch(normalized, "^[0-9]{5}$") ? normalized : string.Empty;
    }

    private static bool TokensMatch(string left, string right)
    {
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(left), Encoding.ASCII.GetBytes(right));
    }

    private static bool IsAllowedBrowserOrigin(string origin)
    {
        return origin == "https://scanbox.tech"
            || origin == "https://www.scanbox.tech"
            || origin == "https://dvvtech.github.io"
            || origin == "http://localhost:8080"
            || origin == "http://127.0.0.1:8080";
    }

    private static async Task CloseQuietlyAsync(Peer peer)
    {
        try
        {
            if (peer.Socket.State == WebSocketState.Open || peer.Socket.State == WebSocketState.CloseReceived)
            {
                await peer.Socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Connection closed", CancellationToken.None);
            }
        }
        catch (WebSocketException)
        {
        }
    }

    private sealed record TagScanCandidate(string Token, int SubjectId, string RfidTag);

    private sealed class Peer
    {
        private readonly SemaphoreSlim _sendLock = new(1, 1);

        public Peer(WebSocket socket, string token)
        {
            Socket = socket;
            Token = token;
        }

        public Guid Id { get; } = Guid.NewGuid();
        public WebSocket Socket { get; }
        public string Token { get; }

        public async Task SendTextAsync(string message, CancellationToken cancellationToken)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(message);
            await _sendLock.WaitAsync(cancellationToken);
            try
            {
                if (Socket.State == WebSocketState.Open)
                {
                    await Socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, cancellationToken);
                }
            }
            finally
            {
                _sendLock.Release();
            }
        }
    }
}

