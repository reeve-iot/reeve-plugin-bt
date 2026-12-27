using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Reeve.Adapters.Bluetooth.Tests;

internal sealed class TemporaryDeviceStore : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("reeve-bt-");

    public string FilePath => Path.Combine(_directory.FullName, FileDeviceStore.FileName);

    public FileDeviceStore Open(ILogger<FileDeviceStore>? logger = null) => new(
        Options.Create(new BluetoothAdapterOptions { BindkeyStorePath = Path.Combine(_directory.FullName, "bindkeys.dat") }),
        logger ?? NullLogger<FileDeviceStore>.Instance);

    public void Dispose() => _directory.Delete(recursive: true);
}
