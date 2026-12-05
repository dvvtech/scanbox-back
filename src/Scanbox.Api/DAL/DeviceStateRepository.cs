using Microsoft.EntityFrameworkCore;
using Scanbox.Api.DAL.Entities;

namespace Scanbox.Api.DAL;

public sealed class DeviceStateRepository(IDbContextFactory<ScanboxDbContext> contextFactory) : IDeviceStateRepository
{
    public async Task<DeviceState?> GetAsync(string macAddress, CancellationToken cancellationToken)
    {
        await using ScanboxDbContext db = await contextFactory.CreateDbContextAsync(cancellationToken);

        return await db.Devices
            .AsNoTracking()
            .Where(device => device.MacAddress == macAddress)
            .Select(device => new DeviceState(
                device.MacAddress,
                device.PairingCode,
                device.DeviceName ?? DeviceEntity.DefaultDeviceName,
                device.ClassName ?? string.Empty,
                device.ScanDurationSeconds,
                device.TagMappings
                    .OrderBy(mapping => mapping.SubjectId)
                    .Select(mapping => new RfidTagMapping(mapping.SubjectId, mapping.RfidTag))
                    .ToList()))
            .SingleOrDefaultAsync(cancellationToken);
    }

    public async Task RegisterConnectionAsync(string macAddress, string pairingCode, CancellationToken cancellationToken)
    {
        await using ScanboxDbContext db = await contextFactory.CreateDbContextAsync(cancellationToken);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DeviceEntity device = await GetOrCreateDeviceAsync(db, macAddress, pairingCode, now, cancellationToken);

        device.LastSeenAtUtc = now;

        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task SaveClassNameAsync(
        string macAddress,
        string pairingCode,
        string className,
        CancellationToken cancellationToken)
    {
        await using ScanboxDbContext db = await contextFactory.CreateDbContextAsync(cancellationToken);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DeviceEntity device = await GetOrCreateDeviceAsync(db, macAddress, pairingCode, now, cancellationToken);

        device.ClassName = string.IsNullOrWhiteSpace(className) ? null : className;

        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task SaveDeviceNameAsync(
        string macAddress,
        string pairingCode,
        string deviceName,
        CancellationToken cancellationToken)
    {
        await using ScanboxDbContext db = await contextFactory.CreateDbContextAsync(cancellationToken);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DeviceEntity device = await GetOrCreateDeviceAsync(db, macAddress, pairingCode, now, cancellationToken);

        string trimmedName = deviceName.Trim();
        device.DeviceName = trimmedName.Length == 0 ? DeviceEntity.DefaultDeviceName : trimmedName;

        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task SaveScanDurationSecondsAsync(
        string macAddress,
        string pairingCode,
        int seconds,
        CancellationToken cancellationToken)
    {
        await using ScanboxDbContext db = await contextFactory.CreateDbContextAsync(cancellationToken);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DeviceEntity device = await GetOrCreateDeviceAsync(db, macAddress, pairingCode, now, cancellationToken);

        device.ScanDurationSeconds = Math.Clamp(seconds, 3, 20);

        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<TagMappingSaveResult> SaveTagMappingAsync(
        string macAddress,
        string pairingCode,
        int subjectId,
        string rfidTag,
        CancellationToken cancellationToken)
    {
        await using ScanboxDbContext db = await contextFactory.CreateDbContextAsync(cancellationToken);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DeviceEntity device = await GetOrCreateDeviceAsync(db, macAddress, pairingCode, now, cancellationToken);

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        TagMappingEntity? mappingForTag = await db.TagMappings
            .SingleOrDefaultAsync(
                mapping => mapping.DeviceId == device.Id && mapping.RfidTag == rfidTag,
                cancellationToken);
        if (mappingForTag is not null && mappingForTag.SubjectId != subjectId)
        {
            await transaction.RollbackAsync(cancellationToken);
            return new TagMappingSaveResult(false, mappingForTag.SubjectId);
        }

        TagMappingEntity? mappingForSubject = await db.TagMappings
            .SingleOrDefaultAsync(
                mapping => mapping.DeviceId == device.Id && mapping.SubjectId == subjectId,
                cancellationToken);
        if (mappingForSubject is null)
        {
            db.TagMappings.Add(new TagMappingEntity
            {
                Id = Guid.NewGuid(),
                DeviceId = device.Id,
                SubjectId = subjectId,
                RfidTag = rfidTag
            });
        }
        else
        {
            mappingForSubject.RfidTag = rfidTag;
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new TagMappingSaveResult(true, 0);
    }

    public async Task<bool> DeleteTagMappingAsync(
        string macAddress,
        string pairingCode,
        int subjectId,
        CancellationToken cancellationToken)
    {
        await using ScanboxDbContext db = await contextFactory.CreateDbContextAsync(cancellationToken);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DeviceEntity device = await GetOrCreateDeviceAsync(db, macAddress, pairingCode, now, cancellationToken);

        int deleted = await db.TagMappings
            .Where(mapping => mapping.DeviceId == device.Id && mapping.SubjectId == subjectId)
            .ExecuteDeleteAsync(cancellationToken);

        await db.SaveChangesAsync(cancellationToken);
        return deleted > 0;
    }

    private static async Task<DeviceEntity> GetOrCreateDeviceAsync(
        ScanboxDbContext db,
        string macAddress,
        string pairingCode,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        DeviceEntity? device = await db.Devices
            .SingleOrDefaultAsync(existing => existing.MacAddress == macAddress, cancellationToken);

        if (device is null)
        {
            device = new DeviceEntity
            {
                Id = Guid.NewGuid(),
                MacAddress = macAddress,
                PairingCode = pairingCode,
                DeviceName = DeviceEntity.DefaultDeviceName,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };
            db.Devices.Add(device);
            return device;
        }

        // The pairing code is stored on the device. If it changed, the profile data
        // saved for the previous code no longer belongs to this device.
        if (!string.Equals(device.PairingCode, pairingCode, StringComparison.Ordinal))
        {
            device.PairingCode = pairingCode;
            device.DeviceName = DeviceEntity.DefaultDeviceName;
            device.ScanDurationSeconds = 5;
            device.ClassName = null;

            await db.TagMappings
                .Where(mapping => mapping.DeviceId == device.Id)
                .ExecuteDeleteAsync(cancellationToken);
        }

        device.UpdatedAtUtc = now;
        return device;
    }
}
