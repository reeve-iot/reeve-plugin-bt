using AwesomeAssertions;
using Reeve.Adapters.Bluetooth.BlueZ;
using Tmds.DBus.Protocol;
using Xunit;

namespace Reeve.Adapters.Bluetooth.Tests;

public class BlueZConvertTests
{
    [Fact]
    public void An_invalidated_RSSI_is_not_an_advertisement_change()
    {
        var changes = Device1Properties.CreateUninitialized();
        changes.SetInvalidated(Device1Property.RSSI);

        var mapped = BlueZConvert.ToChanges((IChangedDevice1Properties)changes);

        mapped.Changed.Should().BeEmpty();
        BleAdvertisementTracker.ShouldReemit(mapped).Should().BeFalse(
            "BlueZ invalidates RSSI on every device when discovery stops; re-emitting would publish stale readings");
    }

    [Fact]
    public void New_advertisement_values_are_changes()
    {
        var changes = Device1Properties.CreateUninitialized();
        changes.RSSI = -61;
        changes.ServiceData = new Dictionary<string, VariantValue>();

        var mapped = BlueZConvert.ToChanges((IChangedDevice1Properties)changes);

        mapped.Changed.Select(c => c.Key).Should().BeEquivalentTo("RSSI", "ServiceData");
        BleAdvertisementTracker.ShouldReemit(mapped).Should().BeTrue();
    }

    [Fact]
    public void Powering_off_maps_to_a_lost_scan()
    {
        var changes = Adapter1Properties.CreateUninitialized();
        changes.Powered = false;

        BlueZScanLoss.FromAdapterProperties(BlueZConvert.ToChanges((IChangedAdapter1Properties)changes))
            .Should().NotBeNull();
    }

    [Fact]
    public void Device_properties_keep_byte_arrays_and_skip_other_variants()
    {
        var props = Device1Properties.CreateUninitialized();
        props.Address = "A4:C1:38:00:00:01";
        props.ServiceData = new Dictionary<string, VariantValue> { ["fcd2"] = VariantValue.Array(new byte[] { 0x40, 0x01 }) };
        props.ManufacturerData = new Dictionary<ushort, VariantValue> { [0x0499] = "not bytes" };

        var mapped = BlueZConvert.ToDeviceProperties(props);

        mapped.Rssi.Should().Be(0, "an absent RSSI reads as 0, as it did with Linux.Bluetooth");
        mapped.Name.Should().BeNull();
        mapped.ServiceData!["fcd2"].Should().Equal(0x40, 0x01);
        mapped.ManufacturerData.Should().BeEmpty();
    }
}
