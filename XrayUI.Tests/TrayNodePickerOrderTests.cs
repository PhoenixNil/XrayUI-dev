using XrayUI.Models;
using XrayUI.Services;

namespace XrayUI.Tests;

public sealed class TrayNodePickerOrderTests
{
    private static ServerEntry Node(string id, bool favorite = false) =>
        new() { Id = id, Name = id, IsFavorite = favorite };

    private static List<string> Ids(IEnumerable<ServerEntry> servers) => servers.Select(s => s.Id).ToList();

    [Fact]
    public void CurrentComesFirstThenRecentsThenFavoritesThenTheRestInListOrder()
    {
        ServerEntry[] servers =
        [
            Node("a"), Node("b", favorite: true), Node("c"), Node("d", favorite: true), Node("e"), Node("f"),
        ];

        var ordered = TrayNodePickerOrder.Order(servers, servers[4], ["c", "a"]);

        Assert.Equal(["e", "c", "a", "b", "d", "f"], Ids(ordered));
    }

    [Fact]
    public void EveryNodeAppearsOnceWhateverGroupsItBelongsTo()
    {
        ServerEntry[] servers = [Node("a", favorite: true), Node("b", favorite: true), Node("c")];

        var ordered = TrayNodePickerOrder.Order(servers, servers[0], ["a", "b", "a"]);

        Assert.Equal(["a", "b", "c"], Ids(ordered));
    }

    [Fact]
    public void RecentIdsThatAreGoneOrBlankAreSkipped()
    {
        ServerEntry[] servers = [Node("a"), Node("b"), Node("c")];

        var ordered = TrayNodePickerOrder.Order(servers, null, ["gone", "", "c", "c"]);

        Assert.Equal(["c", "a", "b"], Ids(ordered));
    }

    [Fact]
    public void ACurrentNodeNoLongerInTheListIsNotShown()
    {
        ServerEntry[] servers = [Node("a"), Node("b")];

        var ordered = TrayNodePickerOrder.Order(servers, Node("deleted"), []);

        Assert.Equal(["a", "b"], Ids(ordered));
    }

    [Fact]
    public void RecentIdPromotesOnlyTheFirstEntryWithThatId()
    {
        var first = Node("shared");
        var second = Node("shared");
        var favorite = Node("favorite", favorite: true);

        var ordered = TrayNodePickerOrder.Order([favorite, first, second, first], null, ["shared"]);

        Assert.Equal([first, favorite, second], ordered);
    }

    [Fact]
    public void AnEmptyListGivesAnEmptyResult()
    {
        Assert.Empty(TrayNodePickerOrder.Order([], null, ["a"]));
    }
}
