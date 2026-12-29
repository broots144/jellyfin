using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Emby.Server.Implementations.Library;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations;
using Jellyfin.Extensions.Json;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Jellyfin.Server.Integration.Tests;

/// <summary>
/// Drives the real server over HTTP: scan files, mark episodes played, delete the files, scan again, ask for Next Up.
/// </summary>
public sealed class NextUpDeletedEpisodeProbeTests : IAsyncLifetime
{
    private readonly JellyfinApplicationFactory _factory = new();
    private HttpClient _client = null!;
    private string _root = null!;

    public async ValueTask InitializeAsync()
    {
        _client = _factory.CreateClient();
        _client.DefaultRequestHeaders.AddAuthHeader(await AuthHelper.CompleteStartupAsync(_client));

        // Not below the data path: the database stores those paths with a placeholder
        _root = Directory.CreateTempSubdirectory("jellyfin-next-up-").FullName;
    }

    public ValueTask DisposeAsync()
    {
        _client.Dispose();
        _factory.Dispose();
        Directory.Delete(_root, true);
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Home_OnlyPlayedEpisodeDeleted_OffersTheNext()
    {
        AddFiles("A", "Alpha (2020)", (1, 1), (1, 2));
        await AddLibrary("A");
        await Play("Alpha", 1, 1);
        await Delete("A", "Alpha (2020)", 1, 1);

        Assert.Equal(["Alpha S1E2"], await NextUp());
    }

    [Fact]
    public async Task Home_SkippedEarlierEpisode_OffersTheOneAfterTheDeleted()
    {
        AddFiles("A", "Alpha (2020)", (1, 1), (1, 2), (1, 3));
        await AddLibrary("A");
        await Play("Alpha", 1, 2);
        Assert.Equal(["Alpha S1E3"], await NextUp());
        await Delete("A", "Alpha (2020)", 1, 2);

        Assert.Equal(["Alpha S1E3"], await NextUp());
    }

    [Fact]
    public async Task SeriesPage_SkippedEarlierEpisode_OffersTheOneAfterTheDeleted()
    {
        AddFiles("A", "Alpha (2020)", (1, 1), (1, 2), (1, 3));
        await AddLibrary("A");
        var query = "?seriesId=" + await SeriesId("Alpha");
        await Play("Alpha", 1, 2);
        Assert.Equal(["Alpha S1E3"], await NextUp(query));
        await Delete("A", "Alpha (2020)", 1, 2);

        Assert.Equal(["Alpha S1E3"], await NextUp(query));
    }

    [Fact]
    public async Task Home_DeletedEpisodeNumber1000_OffersTheNext()
    {
        AddFiles("A", "Alpha (2020) [tvdbid=81797]", (1, 999), (1, 1000), (1, 1001));
        await AddLibrary("A");
        await Play("Alpha", 1, 1000);
        Assert.Equal(["Alpha S1E1001"], await NextUp());
        await Delete("A", "Alpha (2020) [tvdbid=81797]", 1, 1000);

        Assert.Equal(["Alpha S1E1001"], await NextUp());
    }

    [Fact]
    public async Task Home_DeletedEpisodeOfAYearSeason_OffersTheNext()
    {
        AddFiles("A", "Alpha (2020) [tvdbid=81797]", (2019, 4), (2019, 5), (2019, 6));
        await AddLibrary("A");
        await Play("Alpha", 2019, 5);
        Assert.Equal(["Alpha S2019E6"], await NextUp());
        await Delete("A", "Alpha (2020) [tvdbid=81797]", 2019, 5);

        Assert.Equal(["Alpha S2019E6"], await NextUp());
    }

    [Fact]
    public async Task Home_SameShowInTwoLibraries_StillOffersIt()
    {
        AddFiles("A", "Alpha (2020) [tvdbid=81797]", (1, 1), (1, 2));
        AddFiles("B", "Alpha (2020) [tvdbid=81797]", (1, 1), (1, 2));
        await AddLibrary("A");
        await AddLibrary("B");
        await Play("Alpha", 1, 1, "A");
        TestContext.Current.TestOutputHelper!.WriteLine("before: " + string.Join(", ", await NextUp(withLibrary: true)));
        await Delete("A", "Alpha (2020) [tvdbid=81797]", 1, 1);
        var after = await NextUp(withLibrary: true);
        TestContext.Current.TestOutputHelper!.WriteLine("after: " + string.Join(", ", after));

        Assert.Contains("A:Alpha S1E2", after);
    }

    [Fact]
    public async Task Home_SameShowInALibraryTheUserCannotSee_StillOffersIt()
    {
        AddFiles("A", "Alpha (2020) [tvdbid=81797]", (1, 1), (1, 2));
        AddFiles("B", "Alpha (2020) [tvdbid=81797]", (1, 1), (1, 2));
        await AddLibrary("A");
        await AddLibrary("B");
        await RestrictTo("A");
        await Play("Alpha", 1, 1, "A");
        Assert.Equal(["A:Alpha S1E2"], await NextUp(withLibrary: true));
        await Delete("A", "Alpha (2020) [tvdbid=81797]", 1, 1);

        Assert.Equal(["A:Alpha S1E2"], await NextUp(withLibrary: true));
    }

    [Fact]
    public async Task Home_DeletedEpisodeWasTheMostRecentPlay_SortsFirst()
    {
        AddFiles("A", "Alpha (2020)", (1, 1), (1, 2));
        AddFiles("A", "Beta (2021)", (1, 1), (1, 2));
        await AddLibrary("A");
        await Play("Alpha", 1, 1, daysAgo: 5);
        await Play("Beta", 1, 1, daysAgo: 1);
        Assert.Equal(["Beta S1E2", "Alpha S1E2"], await NextUp());
        await Delete("A", "Beta (2021)", 1, 1);

        Assert.Equal(["Beta S1E2", "Alpha S1E2"], await NextUp());
    }

    [Fact]
    public async Task Home_PartlyWatchedEpisodeDeleted_IsNotTakenAsWatched()
    {
        AddFiles("A", "Alpha (2020)", (1, 1), (1, 2), (1, 3), (1, 4));
        await AddLibrary("A");
        await Play("Alpha", 1, 1);
        await PlayPartly("Alpha", 1, 3);
        Assert.Equal(["Alpha S1E2"], await NextUp());
        await Delete("A", "Alpha (2020)", 1, 3);

        Assert.Equal(["Alpha S1E2"], await NextUp());
    }

    [Fact]
    public async Task Home_SpecialAiringBeforeTheDeletedEpisode_IsNotOffered()
    {
        Assert.True(_factory.Services.GetRequiredService<IServerConfigurationManager>().Configuration.DisplaySpecialsWithinSeasons);
        AddFiles("A", "Alpha (2020)", (0, 1), (1, 1), (1, 2));
        await WriteSpecialNfo();
        await AddLibrary("A");
        await Play("Alpha", 1, 1);
        Assert.Equal(["Alpha S1E2"], await NextUp());
        await Delete("A", "Alpha (2020)", 1, 1);

        Assert.Equal(["Alpha S1E2"], await NextUp());
    }

    [Fact]
    public async Task Home_OnlyPlayIsOlderThanTheCutoff_IsNotOffered()
    {
        AddFiles("A", "Alpha (2020)", (1, 1), (1, 2));
        await AddLibrary("A");
        await Play("Alpha", 1, 1, daysAgo: 60);
        await Delete("A", "Alpha (2020)", 1, 1);

        Assert.Empty(await NextUp(Cutoff(30)));
    }

    [Fact]
    public async Task Home_OldDeletedPlayFurtherAhead_DoesNotReplaceNewerProgress()
    {
        AddFiles("A", "Alpha (2020)", (1, 1), (1, 2), (2, 1));
        await AddLibrary("A");
        await Play("Alpha", 2, 1, daysAgo: 60);
        await Delete("A", "Alpha (2020)", 2, 1);
        await Play("Alpha", 1, 1, daysAgo: 1);

        Assert.Equal(["Alpha S1E2"], await NextUp());
    }

    [Fact]
    public async Task Rewatching_OnlyPlayedEpisodeDeleted_DoesNotAddASpecial()
    {
        AddFiles("A", "Alpha (2020)", (0, 1), (1, 1), (1, 2));
        await WriteSpecialNfo();
        await AddLibrary("A");
        await Play("Alpha", 1, 1);
        await Delete("A", "Alpha (2020)", 1, 1);

        Assert.Equal(["Alpha S1E2"], await NextUp("?enableRewatching=true"));
    }

    [Fact]
    public async Task Home_SeriesMarkedUnplayedAfterTheDeletion_IsNotOffered()
    {
        AddFiles("A", "Alpha (2020)", (1, 1), (1, 2));
        await AddLibrary("A");
        await Play("Alpha", 1, 1);
        await Delete("A", "Alpha (2020)", 1, 1);
        using var unmark = await _client.DeleteAsync("/UserPlayedItems/" + await SeriesId("Alpha"), TestContext.Current.CancellationToken);
        unmark.EnsureSuccessStatusCode();

        Assert.Empty(await NextUp());
    }

    [Fact]
    public async Task Home_DeletedEpisodeZero_OffersTheNext()
    {
        AddFiles("A", "Alpha (2020)", (1, 0), (1, 1));
        await AddLibrary("A");
        await Play("Alpha", 1, 0);
        Assert.Equal(["Alpha S1E1"], await NextUp());
        await Delete("A", "Alpha (2020)", 1, 0);

        Assert.Equal(["Alpha S1E1"], await NextUp());
    }

    [Fact]
    public async Task Home_EpisodeMarkedUnplayedThenDeleted_IsNotOffered()
    {
        AddFiles("A", "Alpha (2020)", (1, 1), (1, 2));
        await AddLibrary("A");
        await Play("Alpha", 1, 1);
        using var unmark = await _client.DeleteAsync("/UserPlayedItems/" + await EpisodeId("Alpha", 1, 1), TestContext.Current.CancellationToken);
        unmark.EnsureSuccessStatusCode();
        await Delete("A", "Alpha (2020)", 1, 1);

        Assert.Empty(await NextUp());
    }

    [Fact]
    public async Task Home_DeletedEpisodeAddedBack_OffersTheNextOnce()
    {
        AddFiles("A", "Alpha (2020)", (1, 1), (1, 2));
        await AddLibrary("A");
        await Play("Alpha", 1, 1);
        await Delete("A", "Alpha (2020)", 1, 1);
        AddFiles("A", "Alpha (2020)", (1, 1));
        await Scan();

        Assert.Equal(["Alpha S1E2"], await NextUp());
    }

    [Fact]
    public async Task Home_SeriesWithTwoProviderIds_OffersTheNextOnce()
    {
        AddFiles("A", "Alpha (2020) [tvdbid=81797] [imdbid=tt0388629]", (1, 1), (1, 2), (1, 3));
        await AddLibrary("A");
        await Play("Alpha", 1, 2);
        await Delete("A", "Alpha (2020) [tvdbid=81797] [imdbid=tt0388629]", 1, 2);

        Assert.Equal(["Alpha S1E3"], await NextUp());
    }

    [Fact]
    public async Task Home_SeriesStartedAgainWhileDeleting_ContinuesTheSecondRun()
    {
        AddFiles("A", "Alpha (2020)", (1, 1), (1, 2), (2, 1));
        await AddLibrary("A");
        await Play("Alpha", 2, 1, daysAgo: 60);
        await Delete("A", "Alpha (2020)", 2, 1);
        await Play("Alpha", 1, 1, daysAgo: 1);
        await Delete("A", "Alpha (2020)", 1, 1);

        Assert.Equal(["Alpha S1E2"], await NextUp());
    }

    [Fact]
    public async Task Home_SpecialWatchedAfterTheDeletedEpisode_StillOffersTheNext()
    {
        AddFiles("A", "Alpha (2020)", (0, 1), (0, 2), (1, 1), (1, 2));
        await WriteSpecialNfo();
        await AddLibrary("A");
        await Play("Alpha", 1, 1, daysAgo: 2);
        await Delete("A", "Alpha (2020)", 1, 1);
        await Play("Alpha", 0, 2, daysAgo: 1);

        Assert.Equal(["Alpha S1E2"], await NextUp());
    }

    private static string Cutoff(int days)
        => "?nextUpDateCutoff=" + DateTime.UtcNow.AddDays(-days).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    private string FilePath(string library, string series, int season, int episode)
    {
        var name = series.Split(" (")[0];
        return Path.Combine(_root, library, series, FormattableString.Invariant($"Season {season:00}"), FormattableString.Invariant($"{name} S{season:00}E{episode:00}.mkv"));
    }

    private void AddFiles(string library, string series, params (int Season, int Episode)[] episodes)
    {
        foreach (var (season, episode) in episodes)
        {
            var path = FilePath(library, series, season, episode);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, new byte[1024]);
        }
    }

    private Task WriteSpecialNfo()
        => File.WriteAllTextAsync(
            Path.ChangeExtension(FilePath("A", "Alpha (2020)", 0, 1), ".nfo"),
            "<episodedetails><title>Special</title><season>0</season><episode>1</episode><airsbefore_season>1</airsbefore_season><airsbefore_episode>1</airsbefore_episode></episodedetails>",
            TestContext.Current.CancellationToken);

    private async Task AddLibrary(string name)
    {
        var options = new LibraryOptions
        {
            PathInfos = [new MediaPathInfo(Path.Combine(_root, name))],
            TypeOptions = [new() { Type = "Series" }, new() { Type = "Season" }, new() { Type = "Episode" }],
            EnableRealtimeMonitor = false
        };
        await _factory.Services.GetRequiredService<ILibraryManager>().AddVirtualFolder(name, CollectionTypeOptions.tvshows, options, false);
        await Scan();
    }

    private async Task Scan()
    {
        var library = (LibraryManager)_factory.Services.GetRequiredService<ILibraryManager>();
        await library.ValidateMediaLibraryInternal(new Progress<double>(), TestContext.Current.CancellationToken);

        // The dummy files cannot be probed, so their first refresh never completes, and each scan would hand them
        // the detached user data of a deleted copy again. Files that can be probed only get it once.
        foreach (var episode in library.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Episode] }))
        {
            if (episode.DateLastRefreshed == DateTime.MinValue)
            {
                episode.DateLastRefreshed = DateTime.UtcNow;
                await episode.UpdateToRepositoryAsync(ItemUpdateType.None, TestContext.Current.CancellationToken);
            }
        }
    }

    private async Task Delete(string library, string series, int season, int episode)
    {
        var path = FilePath(library, series, season, episode);
        File.Delete(path);
        await Scan();
        await using var context = await CreateContext();
        Assert.False(await context.BaseItems.AnyAsync(i => i.Path == path, TestContext.Current.CancellationToken));
    }

    private Task<JellyfinDbContext> CreateContext()
        => _factory.Services.GetRequiredService<IDbContextFactory<JellyfinDbContext>>().CreateDbContextAsync(TestContext.Current.CancellationToken);

    private async Task<Guid> EpisodeId(string series, int season, int episode, string library = "A")
    {
        var folder = Path.Combine(_root, library, series);
        await using var context = await CreateContext();
        return await context.BaseItems.AsNoTracking()
            .Where(i => i.Path!.StartsWith(folder) && i.ParentIndexNumber == season && i.IndexNumber == episode)
            .Select(i => i.Id)
            .SingleAsync(TestContext.Current.CancellationToken);
    }

    private async Task<Guid> SeriesId(string series)
    {
        var type = typeof(MediaBrowser.Controller.Entities.TV.Series).FullName;
        await using var context = await CreateContext();
        return await context.BaseItems.AsNoTracking()
            .Where(i => i.Type == type && i.Path!.StartsWith(Path.Combine(_root, "A", series)))
            .Select(i => i.Id)
            .SingleAsync(TestContext.Current.CancellationToken);
    }

    private async Task Play(string series, int season, int episode, string library = "A", int daysAgo = 1)
    {
        var date = DateTime.UtcNow.AddDays(-daysAgo).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        using var response = await _client.PostAsync($"/UserPlayedItems/{await EpisodeId(series, season, episode, library)}?datePlayed={date}", null, TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
    }

    private async Task PlayPartly(string series, int season, int episode)
    {
        var data = new UpdateUserItemDataDto { PlaybackPositionTicks = TimeSpan.FromMinutes(5).Ticks, LastPlayedDate = DateTime.UtcNow, Played = false };
        using var response = await _client.PostAsJsonAsync($"/UserItems/{await EpisodeId(series, season, episode)}/UserData", data, JsonDefaults.Options, TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
    }

    private async Task RestrictTo(string library)
    {
        var folder = _factory.Services.GetRequiredService<ILibraryManager>().GetVirtualFolders().Single(f => f.Name == library);
        var user = await AuthHelper.GetUserDtoAsync(_client);
        user.Policy.EnableAllFolders = false;
        user.Policy.EnabledFolders = [Guid.Parse(folder.ItemId)];
        using var response = await _client.PostAsJsonAsync($"/Users/{user.Id}/Policy", user.Policy, JsonDefaults.Options, TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
    }

    private async Task<List<string>> NextUp(string query = "", bool withLibrary = false)
    {
        var separator = query.Length == 0 ? "?" : "&";
        var result = await _client.GetFromJsonAsync<QueryResult<BaseItemDto>>("/Shows/NextUp" + query + separator + "fields=Path", JsonDefaults.Options, TestContext.Current.CancellationToken);
        return result!.Items
            .Select(i => (withLibrary ? Path.GetRelativePath(_root, i.Path).Split(Path.DirectorySeparatorChar)[0] + ":" : string.Empty)
                + FormattableString.Invariant($"{i.SeriesName.Split(" (")[0]} S{i.ParentIndexNumber}E{i.IndexNumber}"))
            .ToList();
    }
}
