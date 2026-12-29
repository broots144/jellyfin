using System;
using System.Linq;
using Emby.Server.Implementations.Data;
using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Server.Implementations.Item;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Entities;
using Xunit;
using LinkedChildType = Jellyfin.Database.Implementations.Entities.LinkedChildType;

namespace Jellyfin.Server.Implementations.Tests.Item;

public sealed class DetachedNextUpTests : SqliteDbTestFixture
{
    private static readonly DateTime PlayedAt = new(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Placeholder = BaseItemRepository.PlaceholderId;
    private readonly User _user = new("user", "auth", "reset");
    private readonly Guid _library = Guid.NewGuid();
    private readonly NextUpService _service;

    public DetachedNextUpTests()
    {
        var lookup = new ItemTypeLookup();
        _service = new NextUpService(CreateDbContextFactory(), lookup, CreateBaseItemRepository(lookup));
        using var context = CreateDbContext();
        context.Users.Add(_user);
        context.SaveChanges();
    }

    [Theory]
    [InlineData("Tvdb", "456789")]
    [InlineData("IMDb", "tt1234567")]
    [InlineData("Custom", "show-9")]
    public void DetachedProviderKey_UsesPresentationAndPosition(string provider, string identity)
    {
        using var context = CreateDbContext();
        AddSeries(context, "group-en-library", provider, identity);
        AddEpisode(context, "group-en-library", 1);
        AddEpisode(context, "group-en-library", 4, missing: true);
        var next = AddEpisode(context, "group-en-library", 5);
        AddHistory(context, identity + "001003");
        AddHistory(context, identity + "001002", days: -1);
        context.SaveChanges();

        var query = new InternalItemsQuery(_user) { TopParentIds = [_library] };
        var keys = _service.GetNextUpSeriesKeys(query, DateTime.MinValue);
        Assert.Equal("group-en-library", Assert.Single(keys));
        var batch = _service.GetNextUpEpisodesBatch(query, keys, true, true)[keys[0]];
        Assert.Equal(next, batch.NextUp?.Id);
        Assert.Null(batch.LastWatched);
        Assert.Null(batch.NextPlayedForRewatching);
        Assert.Equal((1, 3, PlayedAt), batch.DetachedPosition);
    }

    [Fact]
    public void DetachedHistory_RequiresCompletedRegularEpisodeForThisUserAndLibrary()
    {
        using var context = CreateDbContext();
        var other = new User("other", "auth", "reset");
        context.Users.Add(other);
        AddSeries(context, "show", "Tvdb", "456789");
        AddSeries(context, "other", "Tvdb", "123456", Guid.NewGuid());
        AddSeries(context, "unrelated", "Tmdb", "998877");
        AddHistory(context, "456789001001", user: other);
        AddHistory(context, "456789001002", played: false);
        AddHistory(context, "456789000003");
        AddHistory(context, "45678900100x");
        AddHistory(context, "456789001004", days: -1);
        AddHistory(context, "123456001001");
        AddHistory(context, "998877001001");
        AddHistory(context, "4567890001001");
        context.SaveChanges();

        Assert.Empty(_service.GetNextUpSeriesKeys(new InternalItemsQuery(_user) { TopParentIds = [_library] }, PlayedAt));
    }

    [Theory]
    [InlineData("456789", "001000", 1, 0)]
    [InlineData("81797", "0011000", 1, 1000)]
    [InlineData("tt1234567", "2023015", 2023, 15)]
    [InlineData("456789", "20231015", 2023, 1015)]
    public void EpisodeZeroAndLongNumbers_KeepThePosition(string identity, string suffix, int season, int episode)
    {
        using var context = CreateDbContext();
        AddSeries(context, "show", "Tvdb", identity);
        AddHistory(context, identity + suffix);
        var next = AddEpisode(context, "show", episode + 1, season: season);
        context.SaveChanges();

        var query = new InternalItemsQuery(_user) { TopParentIds = [_library] };
        var keys = _service.GetNextUpSeriesKeys(query, DateTime.MinValue);
        Assert.Equal(["show"], keys);
        var batch = _service.GetNextUpEpisodesBatch(query, keys, false, false)["show"];
        Assert.Equal((season, episode, PlayedAt), batch.DetachedPosition);
        Assert.Equal(next, batch.NextUp?.Id);
    }

    [Theory]
    [InlineData("281232", "001005")]
    [InlineData("281230", "011005")]
    public void LongerIdOfAnotherSeries_IsNotTakenForLongNumbers(string otherIdentity, string suffix)
    {
        using var context = CreateDbContext();
        AddSeries(context, "show", "Tvdb", "28123");
        AddSeries(context, "other", "Tvdb", otherIdentity);
        AddHistory(context, "attached", days: -1, item: AddEpisode(context, "show", 1));
        var next = AddEpisode(context, "show", 2);

        // Also reads as S2001E05 or S01E1005 of the show with the shorter id
        AddHistory(context, otherIdentity + suffix);
        context.SaveChanges();

        var query = new InternalItemsQuery(_user) { TopParentIds = [_library] };
        var keys = _service.GetNextUpSeriesKeys(query, DateTime.MinValue);
        Assert.Equal(["other", "show"], keys);
        Assert.Equal(next, _service.GetNextUpEpisodesBatch(query, keys, false, false)["show"].NextUp?.Id);
    }

    [Fact]
    public void SeriesReset_OnlyIgnoresEarlierHistoryForThisUserAndSeries()
    {
        using var context = CreateDbContext();
        var other = new User("other", "auth", "reset");
        context.Users.Add(other);
        var series = AddSeries(context, "show", "Tvdb", "123456");
        AddSeries(context, "second", "Tvdb", "789012");
        AddHistory(context, "123456002001", days: -1);
        AddHistory(context, "123456002001", days: -1, user: other);
        AddHistory(context, "789012001001", days: -1);
        context.CustomItemDisplayPreferences.Add(new CustomItemDisplayPreferences(_user.Id, series, "Jellyfin.NextUp", "ResetAt", PlayedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture)));
        context.SaveChanges();

        var query = new InternalItemsQuery(_user) { TopParentIds = [_library] };
        Assert.Equal(["second"], _service.GetNextUpSeriesKeys(query, DateTime.MinValue));
        Assert.Equal(["show"], _service.GetNextUpSeriesKeys(new InternalItemsQuery(other) { TopParentIds = [_library] }, DateTime.MinValue));

        AddHistory(context, "123456001001", days: 1);
        var next = AddEpisode(context, "show", 2);
        context.SaveChanges();
        var keys = _service.GetNextUpSeriesKeys(query, DateTime.MinValue);
        Assert.Equal(["show", "second"], keys);
        Assert.Equal(next, _service.GetNextUpEpisodesBatch(query, keys, false, false)["show"].NextUp?.Id);
    }

    [Fact]
    public void SharedProviderId_UsesTheCopyThatLostTheEpisode()
    {
        using var context = CreateDbContext();
        var otherLibrary = Guid.NewGuid();
        AddSeries(context, "one", "Tvdb", "123456");
        AddSeries(context, "two", "Tvdb", "123456", otherLibrary);
        AddEpisode(context, "one", 4, missing: true);
        AddEpisode(context, "two", 4);
        AddHistory(context, "123456001004");
        context.SaveChanges();

        // The other library counts even when the user cannot see it
        Assert.Equal(["one"], _service.GetNextUpSeriesKeys(new InternalItemsQuery(_user) { TopParentIds = [_library, otherLibrary] }, DateTime.MinValue));
        Assert.Equal(["one"], _service.GetNextUpSeriesKeys(new InternalItemsQuery(_user) { TopParentIds = [_library] }, DateTime.MinValue));
        Assert.Empty(_service.GetNextUpSeriesKeys(new InternalItemsQuery(_user) { TopParentIds = [otherLibrary] }, DateTime.MinValue));

        var query = new InternalItemsQuery(_user);
        Assert.Equal((1, 4, PlayedAt), _service.GetNextUpEpisodesBatch(query, ["one"], false, false)["one"].DetachedPosition);
        Assert.Null(_service.GetNextUpEpisodesBatch(query, ["two"], false, false)["two"].DetachedPosition);
    }

    [Fact]
    public void LaterAttachedEpisode_RemainsTheLastWatched()
    {
        using var context = CreateDbContext();
        AddSeries(context, "show", "Tvdb", "123456");
        AddHistory(context, "123456001002");
        AddEpisode(context, "show", 3);
        var last = AddEpisode(context, "show", 4);
        AddHistory(context, "attached", item: last);
        var next = AddEpisode(context, "show", 5);
        context.SaveChanges();

        var query = new InternalItemsQuery(_user) { TopParentIds = [_library] };
        var keys = _service.GetNextUpSeriesKeys(query, DateTime.MinValue);
        var batch = _service.GetNextUpEpisodesBatch(query, keys, false, false)["show"];
        Assert.Equal(last, batch.LastWatched?.Id);
        Assert.Null(batch.DetachedPosition);
        Assert.Equal(next, batch.NextUp?.Id);
    }

    [Fact]
    public void MixedHistory_MergesBeforeLimitAndRespectsCutoff()
    {
        using var context = CreateDbContext();
        var series = AddSeries(context, "new", "Imdb", "tt7777777");
        AddHistory(context, series + "001004");
        AddHistory(context, "tt7777777001004");
        AddHistory(context, "attached", days: -1, item: AddEpisode(context, "old", 2));
        AddHistory(context, "earlier", days: -2, item: AddEpisode(context, "new", 1));
        var next = AddEpisode(context, "new", 5);
        AddEpisode(context, "new", 2);
        context.SaveChanges();

        var query = new InternalItemsQuery(_user) { TopParentIds = [_library] };
        var keys = _service.GetNextUpSeriesKeys(query, DateTime.MinValue);
        Assert.Equal(["new", "old"], keys);
        Assert.Equal(next, _service.GetNextUpEpisodesBatch(query, keys, false, false)["new"].NextUp?.Id);
        Assert.Equal(["new"], _service.GetNextUpSeriesKeys(query, PlayedAt));
        Assert.Empty(_service.GetNextUpSeriesKeys(query, PlayedAt.AddSeconds(1)));
        query.Limit = 1;
        Assert.Equal(["new"], _service.GetNextUpSeriesKeys(query, DateTime.MinValue));
    }

    [Fact]
    public void SingleSeries_UsesTheDetachedPosition()
    {
        using var context = CreateDbContext();
        AddSeries(context, "show", "Tvdb", "123456");
        AddEpisode(context, "show", 1);
        AddHistory(context, "123456001004");
        var next = AddEpisode(context, "show", 5);
        context.SaveChanges();

        // The request for a single series skips GetNextUpSeriesKeys
        Assert.Equal(next, _service.GetNextUpEpisodesBatch(new InternalItemsQuery(_user), ["show"], false, false)["show"].NextUp?.Id);
    }

    [Fact]
    public void OlderDetachedPlay_DoesNotReplaceNewerProgress()
    {
        using var context = CreateDbContext();
        AddSeries(context, "show", "Tvdb", "123456");
        AddHistory(context, "123456002001");
        var last = AddEpisode(context, "show", 1);
        AddHistory(context, "attached", days: 1, item: last);
        var next = AddEpisode(context, "show", 2);
        context.SaveChanges();

        var query = new InternalItemsQuery(_user) { TopParentIds = [_library] };
        var keys = _service.GetNextUpSeriesKeys(query, DateTime.MinValue);
        var batch = _service.GetNextUpEpisodesBatch(query, keys, false, false)["show"];
        Assert.Equal(last, batch.LastWatched?.Id);
        Assert.Null(batch.DetachedPosition);
        Assert.Equal(next, batch.NextUp?.Id);
    }

    [Fact]
    public void SeriesStartedAgain_ContinuesAfterTheLastDetachedPlay()
    {
        using var context = CreateDbContext();
        AddSeries(context, "show", "Tvdb", "123456");
        AddHistory(context, "123456005010");
        AddHistory(context, "123456001001", days: 1);
        var next = AddEpisode(context, "show", 2);
        context.SaveChanges();

        var query = new InternalItemsQuery(_user) { TopParentIds = [_library] };
        var keys = _service.GetNextUpSeriesKeys(query, DateTime.MinValue);
        var batch = _service.GetNextUpEpisodesBatch(query, keys, false, false)["show"];
        Assert.Equal((1, 1, PlayedAt.AddDays(1)), batch.DetachedPosition);
        Assert.Equal(next, batch.NextUp?.Id);
    }

    [Fact]
    public void NewerPlayOfAnAlternateVersion_ReplacesTheDetachedPosition()
    {
        using var context = CreateDbContext();
        AddSeries(context, "show", "Tvdb", "123456");
        AddHistory(context, "123456002001");
        var last = AddEpisode(context, "show", 1);
        var alternate = AddEpisode(context, "show", 1);
        context.BaseItems.Local.Single(i => i.Id.Equals(alternate)).PrimaryVersionId = last;
        context.LinkedChildren.Add(new LinkedChildEntity { ParentId = last, ChildId = alternate, ChildType = LinkedChildType.LocalAlternateVersion });
        AddHistory(context, "alternate", days: 1, item: alternate);
        var next = AddEpisode(context, "show", 2);
        context.SaveChanges();

        var batch = _service.GetNextUpEpisodesBatch(new InternalItemsQuery(_user), ["show"], false, false)["show"];
        Assert.Equal(last, batch.LastWatched?.Id);
        Assert.Equal(next, batch.NextUp?.Id);
    }

    [Fact]
    public void NewerPlayOfAHiddenEpisode_KeepsTheDetachedPosition()
    {
        using var context = CreateDbContext();
        AddSeries(context, "show", "Tvdb", "123456");
        AddEpisode(context, "show", 1);
        AddHistory(context, "123456001004");
        var hidden = AddEpisode(context, "show", 5);
        context.BaseItems.Local.Single(i => i.Id.Equals(hidden)).InheritedParentalRatingValue = 18;
        AddHistory(context, "attached", days: 1, item: hidden);
        var next = AddEpisode(context, "show", 6);
        context.SaveChanges();

        var query = new InternalItemsQuery(_user) { TopParentIds = [_library], MaxParentalRating = new ParentalRatingScore(12, null) };
        var batch = _service.GetNextUpEpisodesBatch(query, _service.GetNextUpSeriesKeys(query, DateTime.MinValue), false, false)["show"];
        Assert.Equal((1, 4, PlayedAt), batch.DetachedPosition);
        Assert.Equal(next, batch.NextUp?.Id);
    }

    [Fact]
    public void SpecialWatchedLater_KeepsTheDetachedPosition()
    {
        using var context = CreateDbContext();
        AddSeries(context, "show", "Tvdb", "123456");
        AddEpisode(context, "show", 1);
        AddHistory(context, "123456001004");
        AddHistory(context, "attached", days: 1, item: AddEpisode(context, "show", 2, season: 0));
        var next = AddEpisode(context, "show", 5);
        context.SaveChanges();

        var batch = _service.GetNextUpEpisodesBatch(new InternalItemsQuery(_user), ["show"], true, false)["show"];
        Assert.Equal((1, 4, PlayedAt), batch.DetachedPosition);
        Assert.Equal(next, batch.NextUp?.Id);
    }

    private Guid AddSeries(JellyfinDbContext context, string key, string provider, string identity, Guid? library = null)
    {
        var series = new BaseItemEntity
        {
            Id = Guid.NewGuid(),
            Type = typeof(Series).FullName!,
            PresentationUniqueKey = key,
            TopParentId = library ?? _library,
            Provider = [new BaseItemProvider { Item = null!, ProviderId = provider, ProviderValue = identity }]
        };
        context.BaseItems.Add(series);
        return series.Id;
    }

    private Guid AddEpisode(JellyfinDbContext context, string key, int number, bool missing = false, int season = 1)
    {
        var id = Guid.NewGuid();
        context.BaseItems.Add(new BaseItemEntity
        {
            Id = id,
            Type = typeof(Episode).FullName!,
            TopParentId = _library,
            SeriesPresentationUniqueKey = key,
            PresentationUniqueKey = id.ToString("N"),
            ParentIndexNumber = season,
            IndexNumber = number,
            IsVirtualItem = missing
        });
        return id;
    }

    private void AddHistory(JellyfinDbContext context, string key, int days = 0, Guid? item = null, User? user = null, bool played = true)
        => context.UserData.Add(new UserData
        {
            ItemId = item ?? Placeholder,
            CustomDataKey = key,
            UserId = (user ?? _user).Id,
            LastPlayedDate = PlayedAt.AddDays(days),
            Played = played,
            User = null!,
            Item = null!
        });
}
