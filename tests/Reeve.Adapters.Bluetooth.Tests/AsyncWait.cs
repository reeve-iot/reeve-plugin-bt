using AwesomeAssertions;

namespace Reeve.Adapters.Bluetooth.Tests;

internal static class AsyncWait
{
    public static async Task UntilAsync(Func<bool> condition, string because, int timeoutMs = 5000, int pollMs = 5)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(pollMs);
        }

        condition().Should().BeTrue(because);
    }
}
