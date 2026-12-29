#pragma warning disable RS0030 // Do not use banned APIs

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Persistence;
using Microsoft.EntityFrameworkCore;
using BaseItemDto = MediaBrowser.Controller.Entities.BaseItem;

namespace Jellyfin.Server.Implementations.Item;

/// <summary>
/// Provides next-up episode query operations.
/// </summary>
public class NextUpService : INextUpService
{
    private static readonly string[] SeriesProviders = ["tvdb", "imdb", "custom"];

    private readonly IDbContextFactory<JellyfinDbContext> _dbProvider;
    private readonly IItemTypeLookup _itemTypeLookup;
    private readonly IItemQueryHelpers _queryHelpers;

    /// <summary>
    /// Initializes a new instance of the <see cref="NextUpService"/> class.
    /// </summary>
    /// <param name="dbProvider">The database context factory.</param>
    /// <param name="itemTypeLookup">The item type lookup.</param>
    /// <param name="queryHelpers">The shared query helpers.</param>
    public NextUpService(
        IDbContextFactory<JellyfinDbContext> dbProvider,
        IItemTypeLookup itemTypeLookup,
        IItemQueryHelpers queryHelpers)
    {
        _dbProvider = dbProvider;
        _itemTypeLookup = itemTypeLookup;
        _queryHelpers = queryHelpers;
    }

    /// <inheritdoc />
    public IReadOnlyList<string> GetNextUpSeriesKeys(InternalItemsQuery filter, DateTime dateCutoff)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(filter.User);

        using var context = _dbProvider.CreateDbContext();

        var query = context.BaseItems
            .AsNoTracking()
            .Where(i => filter.TopParentIds.Contains(i.TopParentId!.Value))
            .Where(i => i.Type == _itemTypeLookup.BaseItemKindNames[BaseItemKind.Episode])
            .Join(
                context.UserData.AsNoTracking().Where(e => e.ItemId != EF.Constant(BaseItemRepository.PlaceholderId)),
                i => new { UserId = filter.User.Id, ItemId = i.Id },
                u => new { u.UserId, u.ItemId },
                (entity, data) => new { Item = entity, UserData = data })
            .GroupBy(g => g.Item.SeriesPresentationUniqueKey)
            .Select(g => new { g.Key, LastPlayedDate = g.Max(u => u.UserData.LastPlayedDate) })
            .Where(g => g.Key != null && g.LastPlayedDate != null && g.LastPlayedDate >= dateCutoff)
            .OrderByDescending(g => g.LastPlayedDate)
            .Select(g => new { Key = g.Key!, Date = g.LastPlayedDate!.Value });

        if (filter.Limit.HasValue)
        {
            query = query.Take(filter.Limit.Value);
        }

        var detached = GetDetachedHistory(context, filter.User.Id, filter.TopParentIds, dateCutoff);
        if (detached.Count == 0)
        {
            return new SeriesKeys(query.Select(x => x.Key).ToArray(), filter.User.Id, detached);
        }

        var dates = query.ToDictionary(x => x.Key, x => x.Date);
        foreach (var (key, position) in detached)
        {
            if (position.Date > dates.GetValueOrDefault(key))
            {
                dates[key] = position.Date;
            }
        }

        var keys = dates.OrderByDescending(x => x.Value).Take(filter.Limit ?? int.MaxValue).Select(x => x.Key);
        return new SeriesKeys(keys.ToArray(), filter.User.Id, detached);
    }

    private Dictionary<string, (int Season, int Episode, DateTime Date)> GetDetachedHistory(
        JellyfinDbContext context, Guid userId, Guid[]? topParentIds, DateTime dateCutoff)
    {
        var history = context.UserData.AsNoTracking()
            .Where(u => u.ItemId == EF.Constant(BaseItemRepository.PlaceholderId) && u.UserId == userId)
            .Where(u => u.Played && u.LastPlayedDate >= dateCutoff)
            .Select(u => new { u.CustomDataKey, u.LastPlayedDate });

        var byIdentity = new Dictionary<string, List<(int Season, int Episode, DateTime Date)>>();
        foreach (var row in history)
        {
            foreach (var (identity, season, episode) in ParseEpisodeKey(row.CustomDataKey))
            {
                if (!byIdentity.TryGetValue(identity, out var positions))
                {
                    positions = [];
                    byIdentity[identity] = positions;
                }

                positions.Add((season, episode, row.LastPlayedDate!.Value));
            }
        }

        var result = new Dictionary<string, (int Season, int Episode, DateTime Date)>();
        if (byIdentity.Count == 0 || topParentIds?.Length == 0)
        {
            return result;
        }

        var identities = byIdentity.Keys.ToArray();
        var ids = identities.Select(k => Guid.TryParseExact(k, "D", out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty)
            .ToArray();
        var series = context.BaseItems.AsNoTracking()
            .Where(s => s.Type == _itemTypeLookup.BaseItemKindNames[BaseItemKind.Series] && s.PresentationUniqueKey != null);
#pragma warning disable CA1304, CA1311 // EF translates parameterless ToLower to SQL LOWER.
        var local = series
            .Where(s => EF.Parameter(ids).Contains(s.Id))
            .Select(s => new { Identity = s.Id.ToString().ToLower(), s.TopParentId, s.PresentationUniqueKey });
        var providers = series
            .SelectMany(s => s.Provider!, (s, p) => new { Series = s, Provider = p })
            .Where(x => EF.Parameter(identities).Contains(x.Provider.ProviderValue))
            .Where(x => SeriesProviders.Contains(x.Provider.ProviderId.ToLower()))
            .Select(x => new { Identity = x.Provider.ProviderValue, x.Series.TopParentId, x.Series.PresentationUniqueKey });
#pragma warning restore CA1304, CA1311
        var matches = local.Concat(providers).ToList();

        // A key with an ordinary number can also look like a long number of a series with a shorter id.
        // Long numbers only count for a series that has them.
        var longNumberKeys = matches
            .Where(x => byIdentity.TryGetValue(x.Identity, out var positions) && positions.Any(p => p.Season > 999 || p.Episode > 999))
            .Select(x => x.PresentationUniqueKey!)
            .Distinct()
            .ToArray();
        var highestNumbers = context.BaseItems.AsNoTracking()
            .Where(e => e.Type == _itemTypeLookup.BaseItemKindNames[BaseItemKind.Episode])
            .WhereOneOrMany(longNumberKeys, e => e.SeriesPresentationUniqueKey!)
            .GroupBy(e => e.SeriesPresentationUniqueKey!)
            .Select(g => new { g.Key, Season = g.Max(e => e.ParentIndexNumber), Episode = g.Max(e => e.IndexNumber) })
            .ToDictionary(g => g.Key, g => (Season: g.Season ?? 0, Episode: g.Episode ?? 0));

        var resets = context.CustomItemDisplayPreferences.AsNoTracking()
            .Where(p => p.UserId == userId && p.Client == "Jellyfin.NextUp" && p.Key == "ResetAt")
            .Join(series, p => p.ItemId, s => s.Id, (p, s) => new { s.PresentationUniqueKey, p.Value })
            .AsEnumerable()
            .GroupBy(p => p.PresentationUniqueKey!)
            .ToDictionary(g => g.Key, g => g.Max(p =>
                DateTime.TryParseExact(p.Value, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var reset) ? reset : DateTime.MinValue));

        // Copies of a show in different libraries share their provider keys, which do not say which copy was played.
        // It was deleted from that one, so a copy that still has the episode is not it.
        var sharedKeys = matches
            .GroupBy(x => x.Identity, x => x.PresentationUniqueKey!)
            .Where(g => g.Distinct().Count() > 1)
            .SelectMany(g => g)
            .Distinct()
            .ToArray();
        var present = context.BaseItems.AsNoTracking()
            .Where(e => e.Type == _itemTypeLookup.BaseItemKindNames[BaseItemKind.Episode] && !e.IsVirtualItem)
            .WhereOneOrMany(sharedKeys, e => e.SeriesPresentationUniqueKey!)
            .Select(e => new { e.SeriesPresentationUniqueKey, e.ParentIndexNumber, e.IndexNumber })
            .AsEnumerable()
            .Select(e => (e.SeriesPresentationUniqueKey!, e.ParentIndexNumber, e.IndexNumber))
            .ToHashSet();

        foreach (var match in matches)
        {
            var key = match.PresentationUniqueKey!;
            if (!byIdentity.TryGetValue(match.Identity, out var positions)
                || !match.TopParentId.HasValue || topParentIds?.Contains(match.TopParentId.Value) == false)
            {
                continue;
            }

            var reset = resets.GetValueOrDefault(key);
            var highest = highestNumbers.GetValueOrDefault(key);
            foreach (var position in positions.Where(p => (p.Season <= 999 || highest.Season > 999) && (p.Episode <= 999 || highest.Episode > 999)))
            {
                if (position.Date > reset
                    && !present.Contains((key, position.Season, position.Episode))
                    && IsLater(position, result.GetValueOrDefault(key)))
                {
                    result[key] = position;
                }
            }
        }

        return result;
    }

    // The user may have started the series again, so of the deleted episodes the last play counts and not the furthest one.
    private static bool IsLater((int Season, int Episode, DateTime Date) play, (int Season, int Episode, DateTime Date) other)
        => (play.Date, play.Season, play.Episode).CompareTo((other.Date, other.Season, other.Episode)) > 0;

    // Episode.GetUserDataKeys appends the season and episode to a key of the series, which is not necessarily its presentation key.
    // Both numbers have at least three digits and no separator, so a key can have more than one possible split.
    private static IEnumerable<(string Identity, int Season, int Episode)> ParseEpisodeKey(string key)
    {
        var digits = key.Length - key.AsSpan().TrimEnd("0123456789").Length;
        for (var length = 6; length <= Math.Min(8, digits) && length < key.Length; length++)
        {
            var suffix = key[^length..];

            // A season has three digits unless it is a year, and a longer number never starts with a zero
            var seasonLength = length == 6 || suffix[0] == '0' ? 3 : 4;
            var season = int.Parse(suffix[..seasonLength], CultureInfo.InvariantCulture);
            var isPadded = length - seasonLength > 3 && suffix[seasonLength] == '0';
            if (season != 0 && !isPadded && (seasonLength == 3 || season is >= 1900 and < 2100))
            {
                yield return (key[..^length], season, int.Parse(suffix[seasonLength..], CultureInfo.InvariantCulture));
            }
        }
    }

    /// <inheritdoc />
    public IReadOnlyDictionary<string, NextUpEpisodeBatchResult> GetNextUpEpisodesBatch(
        InternalItemsQuery filter,
        IReadOnlyList<string> seriesKeys,
        bool includeSpecials,
        bool includeWatchedForRewatching)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(filter.User);

        if (seriesKeys.Count == 0)
        {
            return new Dictionary<string, NextUpEpisodeBatchResult>();
        }

        _queryHelpers.PrepareFilterQuery(filter);
        using var context = _dbProvider.CreateDbContext();

        var userId = filter.User.Id;
        var episodeTypeName = _itemTypeLookup.BaseItemKindNames[BaseItemKind.Episode];

        var lastWatchedBase = context.BaseItems
            .AsNoTracking()
            .Where(e => e.Type == episodeTypeName)
            .Where(e => e.SeriesPresentationUniqueKey != null && seriesKeys.Contains(e.SeriesPresentationUniqueKey))
            .Where(e => e.ParentIndexNumber != 0)
            .Where(DescendantQueryHelper.IsPlayedBy(userId));
        lastWatchedBase = _queryHelpers.ApplyAccessFiltering(context, lastWatchedBase, filter);

        // Use lightweight projection + client-side dedup to avoid the correlated scalar subquery
        // per group that EF generates for GroupBy+OrderByDescending+FirstOrDefault.
        var allPlayedLite = lastWatchedBase
            .Select(e => new
            {
                e.Id,
                e.SeriesPresentationUniqueKey,
                e.ParentIndexNumber,
                e.IndexNumber
            })
            .ToList();

        var lastWatchedInfo = allPlayedLite
            .OrderByDescending(e => e.ParentIndexNumber)
            .ThenByDescending(e => e.IndexNumber)
            .DistinctBy(e => e.SeriesPresentationUniqueKey)
            .ToDictionary(e => e.SeriesPresentationUniqueKey!, e => e.Id);

        // Access filtering leaves only primaries in the base query, but a play can be recorded
        // against any version, so each row is attributed to its group's primary before the join.
        var playedByGroupPrimary = context.UserData
            .AsNoTracking()
            .Where(ud => ud.ItemId != EF.Constant(BaseItemRepository.PlaceholderId))
            .Where(ud => ud.Played)
            .Join(
                context.BaseItems.AsNoTracking(),
                ud => ud.ItemId,
                bi => bi.Id,
                (ud, bi) => new { ud.UserId, ItemId = bi.PrimaryVersionId ?? bi.Id, ud.LastPlayedDate });

        Dictionary<string, Guid> lastWatchedByDateInfo = new();
        if (includeWatchedForRewatching)
        {
            var lastWatchedByDateBase = context.BaseItems
                .AsNoTracking()
                .Where(e => e.Type == episodeTypeName)
                .Where(e => e.SeriesPresentationUniqueKey != null && seriesKeys.Contains(e.SeriesPresentationUniqueKey))
                .Where(e => e.ParentIndexNumber != 0);
            lastWatchedByDateBase = _queryHelpers.ApplyAccessFiltering(context, lastWatchedByDateBase, filter);

            // Use an explicit Join (INNER JOIN) instead of SelectMany on a collection navigation.
            // SelectMany on UserData with a correlated Where would translate to APPLY,
            // which SQLite does not support.
            var playedWithDates = lastWatchedByDateBase
                .Join(
                    playedByGroupPrimary,
                    e => new { UserId = userId, ItemId = e.Id },
                    ud => new { ud.UserId, ud.ItemId },
                    (e, ud) => new { EpisodeId = e.Id, e.SeriesPresentationUniqueKey, ud.LastPlayedDate })
                .ToList();

            lastWatchedByDateInfo = playedWithDates
                .OrderByDescending(x => x.LastPlayedDate)
                .DistinctBy(x => x.SeriesPresentationUniqueKey)
                .ToDictionary(x => x.SeriesPresentationUniqueKey!, x => x.EpisodeId);
        }

        var allLastWatchedIds = lastWatchedInfo.Values
            .Concat(lastWatchedByDateInfo.Values)
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToList();
        var lwQuery = context.BaseItems.AsNoTracking().Where(e => allLastWatchedIds.Contains(e.Id));
        lwQuery = _queryHelpers.ApplyNavigations(lwQuery, filter);
        var lastWatchedEpisodes = lwQuery.ToDictionary(e => e.Id);

        Dictionary<string, List<BaseItemEntity>> specialsBySeriesKey = new();
        if (includeSpecials)
        {
            var specialsQuery = context.BaseItems
                .AsNoTracking()
                .Where(e => e.Type == episodeTypeName)
                .Where(e => e.SeriesPresentationUniqueKey != null && seriesKeys.Contains(e.SeriesPresentationUniqueKey))
                .Where(e => e.ParentIndexNumber == 0)
                .Where(e => !e.IsVirtualItem);
            specialsQuery = _queryHelpers.ApplyAccessFiltering(context, specialsQuery, filter);
            specialsQuery = _queryHelpers.ApplyNavigations(specialsQuery, filter).AsSingleQuery();

            foreach (var special in specialsQuery)
            {
                var key = special.SeriesPresentationUniqueKey!;
                if (!specialsBySeriesKey.TryGetValue(key, out var list))
                {
                    list = new List<BaseItemEntity>();
                    specialsBySeriesKey[key] = list;
                }

                list.Add(special);
            }
        }

        var positionLookup = new Dictionary<string, (int Season, int Episode)>();
        foreach (var kvp in lastWatchedInfo)
        {
            if (kvp.Value != Guid.Empty
                && lastWatchedEpisodes.TryGetValue(kvp.Value, out var lw)
                && lw.ParentIndexNumber.HasValue
                && lw.IndexNumber.HasValue)
            {
                positionLookup[kvp.Key] = (lw.ParentIndexNumber.Value, lw.IndexNumber.Value);
            }
        }

        // A request for a single series does not come from GetNextUpSeriesKeys
        var detached = seriesKeys is SeriesKeys keys && keys.UserId == userId
            ? keys.Detached
            : GetDetachedHistory(context, userId, null, DateTime.MinValue);
        var detachedKeys = seriesKeys.Where(detached.ContainsKey).ToArray();
        if (detachedKeys.Length > 0)
        {
            var lastPlayedDates = lastWatchedBase
                .WhereOneOrMany(detachedKeys, e => e.SeriesPresentationUniqueKey!)
                .Join(
                    playedByGroupPrimary,
                    e => new { UserId = userId, ItemId = e.Id },
                    ud => new { ud.UserId, ud.ItemId },
                    (e, ud) => new { e.SeriesPresentationUniqueKey, ud.LastPlayedDate })
                .GroupBy(e => e.SeriesPresentationUniqueKey)
                .Select(g => new { g.Key, Date = g.Max(e => e.LastPlayedDate) })
                .ToDictionary(e => e.Key!, e => e.Date ?? DateTime.MinValue);

            foreach (var key in detachedKeys)
            {
                var position = detached[key];
                var previous = positionLookup.GetValueOrDefault(key);

                // The user cannot unmark a deleted episode, so any newer play has to be able to replace it
                if ((position.Season, position.Episode).CompareTo(previous) > 0
                    && position.Date > lastPlayedDates.GetValueOrDefault(key))
                {
                    positionLookup[key] = (position.Season, position.Episode);
                    lastWatchedInfo.Remove(key);
                }
            }
        }

        var allUnplayedBase = context.BaseItems
            .AsNoTracking()
            .Where(e => e.Type == episodeTypeName)
            .Where(e => e.SeriesPresentationUniqueKey != null && seriesKeys.Contains(e.SeriesPresentationUniqueKey))
            .Where(e => e.ParentIndexNumber != 0)
            .Where(e => !e.IsVirtualItem)
            .Where(DescendantQueryHelper.IsUnplayedBy(userId));
        allUnplayedBase = _queryHelpers.ApplyAccessFiltering(context, allUnplayedBase, filter);
        var allUnplayedCandidates = allUnplayedBase
            .Select(e => new
            {
                e.Id,
                e.SeriesPresentationUniqueKey,
                e.ParentIndexNumber,
                EpisodeNumber = e.IndexNumber
            })
            .ToList();

        var nextEpisodeIds = new HashSet<Guid>();
        var seriesNextIdMap = new Dictionary<string, Guid>();

        foreach (var seriesKey in seriesKeys)
        {
            var candidates = allUnplayedCandidates
                .Where(c => c.SeriesPresentationUniqueKey == seriesKey);

            if (positionLookup.TryGetValue(seriesKey, out var pos))
            {
                candidates = candidates.Where(c =>
                    c.ParentIndexNumber > pos.Season
                    || (c.ParentIndexNumber == pos.Season && c.EpisodeNumber > pos.Episode));
            }

            var nextCandidate = candidates
                .OrderBy(c => c.ParentIndexNumber)
                .ThenBy(c => c.EpisodeNumber)
                .FirstOrDefault();

            if (nextCandidate is not null && nextCandidate.Id != Guid.Empty)
            {
                nextEpisodeIds.Add(nextCandidate.Id);
                seriesNextIdMap[seriesKey] = nextCandidate.Id;
            }
        }

        var seriesNextPlayedIdMap = new Dictionary<string, Guid>();
        if (includeWatchedForRewatching)
        {
            var allPlayedBase = context.BaseItems
                .AsNoTracking()
                .Where(e => e.Type == episodeTypeName)
                .Where(e => e.SeriesPresentationUniqueKey != null && seriesKeys.Contains(e.SeriesPresentationUniqueKey))
                .Where(e => e.ParentIndexNumber != 0)
                .Where(e => !e.IsVirtualItem)
                .Where(DescendantQueryHelper.IsPlayedBy(userId));
            allPlayedBase = _queryHelpers.ApplyAccessFiltering(context, allPlayedBase, filter);
            var allPlayedCandidates = allPlayedBase
                .Select(e => new
                {
                    e.Id,
                    e.SeriesPresentationUniqueKey,
                    e.ParentIndexNumber,
                    EpisodeNumber = e.IndexNumber
                })
                .ToList();

            foreach (var seriesKey in seriesKeys)
            {
                if (!lastWatchedByDateInfo.TryGetValue(seriesKey, out var lastByDateId))
                {
                    continue;
                }

                var lastByDateEntity = lastWatchedEpisodes.GetValueOrDefault(lastByDateId);
                if (lastByDateEntity is null)
                {
                    continue;
                }

                var playedCandidates = allPlayedCandidates
                    .Where(c => c.SeriesPresentationUniqueKey == seriesKey);

                if (lastByDateEntity.ParentIndexNumber.HasValue && lastByDateEntity.IndexNumber.HasValue)
                {
                    var lastSeason = lastByDateEntity.ParentIndexNumber.Value;
                    var lastEp = lastByDateEntity.IndexNumber.Value;
                    playedCandidates = playedCandidates.Where(c =>
                        c.ParentIndexNumber > lastSeason
                        || (c.ParentIndexNumber == lastSeason && c.EpisodeNumber > lastEp));
                }

                var nextPlayedCandidate = playedCandidates
                    .OrderBy(c => c.ParentIndexNumber)
                    .ThenBy(c => c.EpisodeNumber)
                    .FirstOrDefault();

                if (nextPlayedCandidate is not null && nextPlayedCandidate.Id != Guid.Empty)
                {
                    nextEpisodeIds.Add(nextPlayedCandidate.Id);
                    seriesNextPlayedIdMap[seriesKey] = nextPlayedCandidate.Id;
                }
            }
        }

        var nextEpisodes = new Dictionary<Guid, BaseItemEntity>();
        if (nextEpisodeIds.Count > 0)
        {
            var nextQuery = context.BaseItems.AsNoTracking().Where(e => nextEpisodeIds.Contains(e.Id));
            nextQuery = _queryHelpers.ApplyNavigations(nextQuery, filter).AsSingleQuery();
            nextEpisodes = nextQuery.ToDictionary(e => e.Id);
        }

        var result = new Dictionary<string, NextUpEpisodeBatchResult>();
        foreach (var seriesKey in seriesKeys)
        {
            var batchResult = new NextUpEpisodeBatchResult();

            if (lastWatchedInfo.TryGetValue(seriesKey, out var lwId) && lwId != Guid.Empty)
            {
                if (lastWatchedEpisodes.TryGetValue(lwId, out var entity))
                {
                    batchResult.LastWatched = _queryHelpers.DeserializeBaseItem(entity, filter.SkipDeserialization);
                }
            }

            if (batchResult.LastWatched is null && detached.TryGetValue(seriesKey, out var position))
            {
                batchResult.DetachedPosition = position;
            }

            if (seriesNextIdMap.TryGetValue(seriesKey, out var nextId) && nextEpisodes.TryGetValue(nextId, out var nextEntity))
            {
                batchResult.NextUp = _queryHelpers.DeserializeBaseItem(nextEntity, filter.SkipDeserialization);
            }

            if (includeSpecials && specialsBySeriesKey.TryGetValue(seriesKey, out var specials))
            {
                batchResult.Specials = specials.Select(s => _queryHelpers.DeserializeBaseItem(s, filter.SkipDeserialization)!).ToList();
            }
            else
            {
                batchResult.Specials = Array.Empty<BaseItemDto>();
            }

            if (includeWatchedForRewatching)
            {
                if (lastWatchedByDateInfo.TryGetValue(seriesKey, out var lastByDateId) &&
                    lastWatchedEpisodes.TryGetValue(lastByDateId, out var lastByDateEntity))
                {
                    batchResult.LastWatchedForRewatching = _queryHelpers.DeserializeBaseItem(lastByDateEntity, filter.SkipDeserialization);
                }

                if (seriesNextPlayedIdMap.TryGetValue(seriesKey, out var nextPlayedId) &&
                    nextEpisodes.TryGetValue(nextPlayedId, out var nextPlayedEntity))
                {
                    batchResult.NextPlayedForRewatching = _queryHelpers.DeserializeBaseItem(nextPlayedEntity, filter.SkipDeserialization);
                }
            }

            result[seriesKey] = batchResult;
        }

        return result;
    }

    // Carry the positions through the two stages of a home query without a second history lookup.
    private sealed class SeriesKeys(string[] keys, Guid userId, IReadOnlyDictionary<string, (int Season, int Episode, DateTime Date)> detached)
        : ReadOnlyCollection<string>(keys)
    {
        public Guid UserId { get; } = userId;

        public IReadOnlyDictionary<string, (int Season, int Episode, DateTime Date)> Detached { get; } = detached;
    }
}
