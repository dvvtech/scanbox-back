namespace Scanbox.Api.DAL;

public interface IDeviceStateRepository
{
    Task<DeviceState?> GetAsync(string macAddress, CancellationToken cancellationToken);

    Task RegisterConnectionAsync(string macAddress, string pairingCode, CancellationToken cancellationToken);

    Task SaveClassNameAsync(
        string macAddress,
        string pairingCode,
        string className,
        CancellationToken cancellationToken);

    Task SaveDeviceNameAsync(
        string macAddress,
        string pairingCode,
        string deviceName,
        CancellationToken cancellationToken);

    Task SaveScanDurationSecondsAsync(
        string macAddress,
        string pairingCode,
        int seconds,
        CancellationToken cancellationToken);

    Task<TagMappingSaveResult> SaveTagMappingAsync(
        string macAddress,
        string pairingCode,
        int subjectId,
        string rfidTag,
        CancellationToken cancellationToken);

    Task<bool> DeleteTagMappingAsync(
        string macAddress,
        string pairingCode,
        int subjectId,
        CancellationToken cancellationToken);
}
