using AwesomeAssertions;
using Reeve.Adapters.Bluetooth;
using Xunit;

namespace Reeve.Adapters.Bluetooth.Tests;

public sealed class BlueZAdapterSelectionTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("auto")]
    [InlineData("AUTO")]
    [InlineData(" Auto ")]
    public void AutoDetects_When_Name_Is_Unset_Or_Auto(string? configured)
    {
        BlueZAdapterClient.ShouldAutoDetectAdapter(configured).Should().BeTrue();
    }

    [Theory]
    [InlineData("hci0")]
    [InlineData("hci1")]
    [InlineData("hci2")]
    public void HonoursConfiguredName_When_A_Specific_Adapter_Is_Pinned(string configured)
    {
        BlueZAdapterClient.ShouldAutoDetectAdapter(configured).Should().BeFalse();
    }
}
