using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Bluetooth;

public class BluetoothPluginFactory : IPluginFactory
{
    public string PluginTypeId => BluetoothPluginVariant.PluginTypeId;
    public string DisplayName => BluetoothPluginVariant.DisplayName;
    public string Description => BluetoothPluginVariant.Description;
    public PluginCategory Category => PluginCategory.Input;

    public IReadOnlyList<string> RequestedPermissions =>
        new[] { PluginPermissions.Storage, PluginPermissions.WorkloadsCommand };

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
    {
        return new BluetoothPlugin(instanceId, host);
    }
}
