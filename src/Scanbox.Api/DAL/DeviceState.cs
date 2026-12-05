namespace Scanbox.Api.DAL;

public sealed record RfidTagMapping(int SubjectId, string RfidTag);

public sealed record DeviceState(
    string MacAddress,
    string PairingCode,
    string DeviceName,
    string ClassName,
    int ScanDurationSeconds,
    IReadOnlyList<RfidTagMapping> TagMappings);

public sealed record TagMappingSaveResult(bool Saved, int ExistingSubjectId);
