using System.Collections.Concurrent;
using AwesomeAssertions;
using Xunit;

namespace Reeve.Ble.Decoding.Tests;

public class BleTelemetryAccumulatorTests
{
    private const string Mac = "A4:C1:38:5E:E5:81";

    private static DeviceData Frame(IDictionary<string, object> telemetry, params string[] caps) =>
        new(Vendor: "Xiaomi", ProductId: "055B", FriendlyName: "LYWSD03MMC", Telemetry: telemetry, Capabilities: caps);

    private static DeviceData Temp(double v) => Frame(new Dictionary<string, object> { ["temperature"] = v }, "Temperature");
    private static DeviceData Humidity(double v) => Frame(new Dictionary<string, object> { ["humidity"] = v }, "Humidity");
    private static DeviceData Battery(int v) => Frame(new Dictionary<string, object> { ["battery"] = v }, "Battery");
    private static DeviceData Empty() => Frame(new Dictionary<string, object>());

    [Fact]
    public void Merge_RotatingSingleObjectFrames_ProduceStableCombinedSnapshot()
    {
        var acc = new BleTelemetryAccumulator();

        acc.Merge(Mac, Temp(25.0));
        acc.Merge(Mac, Humidity(46.7));
        var merged = acc.Merge(Mac, Battery(100));

        merged.Telemetry.Should().ContainKey("temperature").WhoseValue.Should().Be(25.0);
        merged.Telemetry.Should().ContainKey("humidity").WhoseValue.Should().Be(46.7);
        merged.Telemetry.Should().ContainKey("battery").WhoseValue.Should().Be(100);
    }

    [Fact]
    public void Merge_EmptyFrame_NeverWipesPreviousReadings()
    {
        var acc = new BleTelemetryAccumulator();
        acc.Merge(Mac, Temp(25.0));

        var merged = acc.Merge(Mac, Empty());

        merged.Telemetry.Should().ContainKey("temperature").WhoseValue.Should().Be(25.0);
    }

    [Fact]
    public void Merge_LatestValuePerKeyWins()
    {
        var acc = new BleTelemetryAccumulator();
        acc.Merge(Mac, Temp(25.0));

        var merged = acc.Merge(Mac, Temp(26.5));

        merged.Telemetry["temperature"].Should().Be(26.5);
    }

    [Fact]
    public void Merge_CapabilityUnion_GrowsMonotonically()
    {
        var acc = new BleTelemetryAccumulator();

        acc.Merge(Mac, Temp(25.0));
        acc.Merge(Mac, Humidity(46.7));
        var merged = acc.Merge(Mac, Battery(100));

        merged.Capabilities.Should().BeEquivalentTo("Temperature", "Humidity", "Battery");
    }

    [Fact]
    public void Merge_CapsGrew_IsTrueOnlyOnFrameThatFirstAddsACapability()
    {
        var acc = new BleTelemetryAccumulator();

        acc.Merge(Mac, Temp(25.0)).CapsGrew.Should().BeTrue("first temperature is a new capability");
        acc.Merge(Mac, Temp(26.0)).CapsGrew.Should().BeFalse("repeat temperature adds no capability");
        acc.Merge(Mac, Humidity(46.7)).CapsGrew.Should().BeTrue("humidity is a new capability");
        acc.Merge(Mac, Empty()).CapsGrew.Should().BeFalse("an empty frame adds no capability");
    }

    [Fact]
    public void Merge_IsIsolatedPerMac()
    {
        var acc = new BleTelemetryAccumulator();
        const string other = "AA:BB:CC:DD:EE:FF";

        acc.Merge(Mac, Temp(25.0));
        var otherMerged = acc.Merge(other, Humidity(30.0));

        otherMerged.Telemetry.Should().ContainKey("humidity");
        otherMerged.Telemetry.Should().NotContainKey("temperature");
        otherMerged.Capabilities.Should().BeEquivalentTo("Humidity");
    }

    [Fact]
    public void Merge_ReturnedSnapshotIsAStableCopy_NotMutatedByLaterFrames()
    {
        var acc = new BleTelemetryAccumulator();
        var first = acc.Merge(Mac, Temp(25.0));

        acc.Merge(Mac, Humidity(46.7));

        first.Telemetry.Should().NotContainKey("humidity", "an earlier returned snapshot must not change under later merges");
    }

    [Fact]
    public void Merge_IsThreadSafe_AcrossConcurrentMacs()
    {
        var acc = new BleTelemetryAccumulator();
        var macs = Enumerable.Range(0, 32).Select(i => $"AA:BB:CC:DD:EE:{i:X2}").ToArray();
        var results = new ConcurrentBag<MergedState>();

        Parallel.ForEach(macs, mac =>
        {
            for (var i = 0; i < 50; i++)
            {
                acc.Merge(mac, Temp(20.0 + i));
                acc.Merge(mac, Humidity(40.0));
                results.Add(acc.Merge(mac, Battery(90)));
            }
        });

        results.Should().NotBeEmpty().And.OnlyContain(m =>
            m.Telemetry.ContainsKey("temperature") &&
            m.Telemetry.ContainsKey("humidity") &&
            m.Telemetry.ContainsKey("battery"));
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 9, 23, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
        public override long GetTimestamp() => Now.UtcTicks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    }

    private static string RandomResolvableMac(int i) => $"4{i >> 16 & 0xF:X}:{i >> 8 & 0xFF:X2}:{i & 0xFF:X2}:7A:3B:22";

    [Fact]
    public void RotatingPhoneAddresses_WhoseFramesDecodeNothing_LeaveNoState()
    {
        var acc = new BleTelemetryAccumulator();

        for (var i = 0; i < 1000; i++)
        {
            acc.Merge(RandomResolvableMac(i), Empty());
        }

        acc.Count.Should().Be(0, "a generic, capability-less frame from an unseen address has nothing to accumulate");
    }

    [Fact]
    public void EmptyFrame_FromAnUnseenAddress_AnswersAsIfItWereStored()
    {
        var acc = new BleTelemetryAccumulator();

        var merged = acc.Merge(Mac, Empty());

        merged.Telemetry.Should().BeEmpty();
        merged.Capabilities.Should().BeEmpty();
        merged.CapsGrew.Should().BeFalse();
        acc.Merge(Mac, Temp(25.0)).CapsGrew.Should().BeTrue("the first real reading still announces its capability");
    }

    [Fact]
    public void DeviceSilentPastTheIdleTtl_IsForgotten()
    {
        var clock = new ManualClock();
        var acc = new BleTelemetryAccumulator(clock, idleTtl: TimeSpan.FromMinutes(60));
        acc.Merge(Mac, Temp(25.0));

        for (var minute = 0; minute < 180; minute += 5)
        {
            clock.Now += TimeSpan.FromMinutes(5);
            acc.Merge("AA:BB:CC:DD:EE:01", Humidity(40.0));
        }

        acc.Count.Should().Be(1);
        var back = acc.Merge(Mac, Humidity(46.7));
        back.CapsGrew.Should().BeTrue("a forgotten device returns as new");
        back.Telemetry.Should().NotContainKey("temperature");
    }

    [Fact]
    public void BeyondCapacity_TheLeastRecentlyHeardDeviceMakesRoom()
    {
        var clock = new ManualClock();
        var acc = new BleTelemetryAccumulator(clock, capacity: 3);
        foreach (var mac in new[] { "01", "02", "03" })
        {
            acc.Merge($"AA:BB:CC:DD:EE:{mac}", Temp(20.0));
            clock.Now += TimeSpan.FromSeconds(1);
        }
        acc.Merge("AA:BB:CC:DD:EE:01", Humidity(40.0));
        clock.Now += TimeSpan.FromSeconds(1);

        acc.Merge("AA:BB:CC:DD:EE:04", Temp(20.0));

        acc.Count.Should().Be(3);
        acc.Merge("AA:BB:CC:DD:EE:02", Empty()).Telemetry.Should().BeEmpty("the least recently heard device was dropped");
        acc.Merge("AA:BB:CC:DD:EE:01", Empty()).Telemetry.Should().ContainKey("humidity");
    }

    [Fact]
    public void Forget_DropsTheDevice_SoItsNextFrameStartsFresh()
    {
        var acc = new BleTelemetryAccumulator();
        acc.Merge(Mac, Temp(25.0));

        acc.Forget(Mac).Should().BeTrue();

        acc.Count.Should().Be(0);
        acc.Merge(Mac, Humidity(46.7)).Telemetry.Should().NotContainKey("temperature");
    }
}
