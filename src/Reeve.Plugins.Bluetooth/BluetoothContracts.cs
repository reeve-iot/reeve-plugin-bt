namespace Reeve.Plugins.Bluetooth;

public enum BluetoothBindkeyDispatchOutcome
{
    Delivered,

    PartiallyDelivered,

    NoAdapterOnline,

    AdapterKeyUnknown,

    SendFailed,

    NoCommandChannel,
}

public readonly record struct BluetoothBindkeyDispatchResult(
    BluetoothBindkeyDispatchOutcome Outcome,
    int Matched,
    int Delivered,
    int Failed)
{
    public bool Applied => Outcome is BluetoothBindkeyDispatchOutcome.Delivered
                                    or BluetoothBindkeyDispatchOutcome.PartiallyDelivered;
}
