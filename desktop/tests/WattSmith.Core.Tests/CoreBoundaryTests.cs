using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using WattSmith.Core.Ride;

namespace WattSmith.Core.Tests;

// Replaces src/lib/ride/engineBoundary.test.ts: Core holds no platform code, and time
// and randomness come only from outside, so every ride can be replayed.
public class CoreBoundaryTests
{
    [Fact]
    public void ReferencesOnlyTheBaseLibraryAndNoClockTimerOrRandomSource()
    {
        using var file = File.OpenRead(typeof(RideReducer).Assembly.Location);
        using var portable = new PEReader(file);
        var metadata = portable.GetMetadataReader();

        Assert.All(
            metadata.AssemblyReferences.Select(handle => metadata.GetString(metadata.GetAssemblyReference(handle).Name)),
            name => Assert.StartsWith("System.", name));

        string[] banned = ["DateTime", "DateTimeOffset", "TimeProvider", "Stopwatch", "Environment", "Random", "RandomNumberGenerator", "Timer", "PeriodicTimer", "Thread"];
        Assert.Empty(metadata.TypeReferences.Select(handle => metadata.GetString(metadata.GetTypeReference(handle).Name)).Intersect(banned));
    }
}
