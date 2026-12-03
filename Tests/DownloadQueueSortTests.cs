using API.Downloads;

namespace Tests;

public class DownloadQueueSortTests
{
    private static readonly List<string> Order = ["c", "a", "b", "d"];
    private static readonly Dictionary<string, int> Left = new() { ["a"] = 5, ["b"] = 120, ["c"] = 5, ["d"] = 1 };
    private static readonly Dictionary<string, string> Names = new() { ["a"] = "blue lock", ["b"] = "Akira", ["c"] = "Chainsaw Man", ["d"] = "Dandadan" };

    [Fact]
    public void Name_IsAlphabeticalIgnoringCase() =>
        Assert.Equal(["b", "a", "c", "d"], DownloadQueue.Sorted(Order, DownloadQueue.QueueSort.Name, Left, Names));

    [Fact]
    public void FewestLeft_KeepsOrderOfTies() =>
        Assert.Equal(["d", "c", "a", "b"], DownloadQueue.Sorted(Order, DownloadQueue.QueueSort.FewestLeft, Left, Names));

    [Fact]
    public void MostLeft_KeepsOrderOfTies() =>
        Assert.Equal(["b", "c", "a", "d"], DownloadQueue.Sorted(Order, DownloadQueue.QueueSort.MostLeft, Left, Names));

    [Fact]
    public void Manual_KeepsTheOrder() =>
        Assert.Equal(Order, DownloadQueue.Sorted(Order, DownloadQueue.QueueSort.Manual, Left, Names));
}
