using System.Collections.Concurrent;
using dy.net.model.dto;
using dy.net.model.entity;
using dy.net.model.response;
using dy.net.repository;
using dy.net.utils;
using Newtonsoft.Json;
using Serilog;
using SqlSugar;

namespace dy.net.service
{
    /// <summary>
    /// 抖音端喜欢/收藏清单抓取、已取消内容清理扫描，以及「刷视频 / 随机复习」进度。
    /// </summary>
    public class DouyinCloudReviewService
    {
        private static readonly SemaphoreSlim ReviewQueueLock = new(1, 1);
        private static readonly ConcurrentDictionary<string, (DateTime At, DouyinCloudOverviewDto Data)> CloudOverviewCache = new();
        private const int CloudPageSize = 18;
        private const int MaxCloudPages = 300;

        private readonly ISqlSugarClient _db;
        private readonly DouyinHttpClientService _http;
        private readonly DouyinVideoRepository _videoRepository;

        public DouyinCloudReviewService(ISqlSugarClient db, DouyinHttpClientService http, DouyinVideoRepository videoRepository)
        {
            _db = db;
            _http = http;
            _videoRepository = videoRepository;
        }

        #region 抖音喜欢 / 收藏清单抓取与已取消清理

        public async Task<DouyinCloudOverviewDto> GetCloudOverviewAsync(string cookieId, CancellationToken ct = default, bool refresh = false)
        {
            var cacheKey = string.IsNullOrWhiteSpace(cookieId) ? "auto" : cookieId.Trim();
            if (!refresh && CloudOverviewCache.TryGetValue(cacheKey, out var cached) && (DateTime.Now - cached.At).TotalMinutes < 10)
                return cached.Data;
            var query = _db.Queryable<DouyinCookie>().Where(x => x.Cookies != null && x.Cookies != "");
            if (!string.IsNullOrWhiteSpace(cookieId)) query = query.Where(x => x.Id == cookieId);
            var cookie = await query.OrderBy(x => x.Id).FirstAsync();
            if (cookie == null) throw new ArgumentException("未找到可用的抖音账号，请先在「抖音授权」页扫码登录");

            var result = new DouyinCloudOverviewDto
            {
                AccountId = cookie.Id,
                AccountName = cookie.UserName,
                FetchedAt = DateTime.Now
            };
            var warnings = new List<string>();

            var favoriteTask = FetchCloudAwemeItemsAsync(cookie, true, ct);
            var collectTask = FetchCloudAwemeItemsAsync(cookie, false, ct);
            await Task.WhenAll(favoriteTask, collectTask);
            var favorite = await favoriteTask;
            var collect = await collectTask;

            var local = await _db.Queryable<DouyinVideo>().Where(x => x.CookieId == cookie.Id).ToListAsync();
            var config = await _db.Queryable<AppConfig>().FirstAsync();
            bool Downloaded(DouyinVideo v) => !string.IsNullOrWhiteSpace(v.VideoSavePath);
            // 同一个作品可能同时出现在喜欢/收藏/关注中：只要本地任意类型已下载，就视为已下载，
            // 避免把“在收藏里已保存的喜欢作品”误报成未下载。
            var localIds = local.Where(x => Downloaded(x) && !string.IsNullOrWhiteSpace(x.AwemeId))
                .Select(x => x.AwemeId).ToHashSet(StringComparer.Ordinal);
            var downloadedVideos = local.Where(x => Downloaded(x) && !string.IsNullOrWhiteSpace(x.Id))
                .GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.First());
            var membershipRows = await _db.Queryable<DouyinVideoCategory>()
                .Where(x => x.CookieId == cookie.Id)
                .ToListAsync();
            var membershipsByVideo = membershipRows
                .Where(x => !string.IsNullOrWhiteSpace(x.VideoId))
                .GroupBy(x => x.VideoId)
                .ToDictionary(g => g.Key, g => g.ToList());

            bool MatchesCategory(DouyinVideo video, VideoTypeEnum type, HashSet<string> cateKeys)
            {
                if (video.ViedoType == type)
                {
                    if (cateKeys == null || cateKeys.Count == 0) return true;
                    if (cateKeys.Contains(video.CateId ?? "") || cateKeys.Contains(video.CateXId ?? "")) return true;
                }
                if (!membershipsByVideo.TryGetValue(video.Id, out var links)) return false;
                return links.Any(link => link.Type == type
                    && (cateKeys == null || cateKeys.Count == 0 || cateKeys.Contains(link.CateId ?? "") || cateKeys.Contains(link.CateXId ?? "")));
            }

            void FillStats(DouyinCloudListStatsDto target, Dictionary<string, Aweme> items, string error)
            {
                target.Error = error;
                if (error != null) return;
                target.CloudTotal = items.Count;
                target.Downloaded = items.Keys.Count(id => localIds.Contains(id));
                target.NotDownloaded = Math.Max(0, target.CloudTotal - target.Downloaded);
            }
            FillStats(result.Favorite, favorite.items, favorite.error);
            FillStats(result.Collect, collect.items, collect.error);
            if (favorite.error != null) warnings.Add("喜欢列表：" + favorite.error);
            if (collect.error != null) warnings.Add("收藏列表：" + collect.error);

            void AddMissing(Dictionary<string, Aweme> items, string type, string typeName)
            {
                foreach (var kv in items)
                {
                    if (localIds.Contains(kv.Key)) continue;
                    var desc = kv.Value?.Desc ?? string.Empty;
                    var blocked = BlockKeywordMatcher.FirstMatch(config?.BlockKeywords, desc);
                    result.MissingVideos.Add(new DouyinCloudMissingVideoDto
                    {
                        AwemeId = kv.Key,
                        Title = desc,
                        Author = kv.Value?.Author?.Nickname,
                        Type = type,
                        TypeName = typeName,
                        Reason = blocked != null
                            ? $"命中黑名单关键词「{blocked}」，同步时会跳过"
                            : "尚未下载，可重置补齐进度后让下一轮同步重新扫描"
                    });
                }
            }
            if (favorite.error == null) AddMissing(favorite.items, DouyinFeedTypes.Favorite, "喜欢");
            if (collect.error == null) AddMissing(collect.items, DouyinFeedTypes.Collect, "收藏");
            result.Favorite.MissingVideos = result.MissingVideos.FindAll(x => x.Type == DouyinFeedTypes.Favorite);
            result.Collect.MissingVideos = result.MissingVideos.FindAll(x => x.Type == DouyinFeedTypes.Collect);

            // 关注列表：用于找出本地已下载但抖音已经取关的博主视频，并统计关注下载进度
            var following = await FetchCloudFollowingIdsAsync(cookie, ct);
            result.FollowingTotal = following.uidSet.Count;
            if (following.error != null)
            {
                result.Follow.Error = following.error;
                warnings.Add("关注列表：" + following.error);
            }
            else
            {
                var followedAuthorIds = new HashSet<string>(following.uidSet, StringComparer.Ordinal);
                foreach (var sec in following.secSet) followedAuthorIds.Add(sec);
                var followVideos = downloadedVideos.Values
                    .Where(v => MatchesCategory(v, VideoTypeEnum.dy_follows, null))
                    .ToList();
                var syncedAuthors = followVideos
                    .Select(v => v.AuthorId)
                    .Where(id => !string.IsNullOrWhiteSpace(id) && followedAuthorIds.Contains(id))
                    .Distinct(StringComparer.Ordinal)
                    .Count();
                result.Follow.CloudTotal = following.uidSet.Count;
                result.Follow.Downloaded = syncedAuthors;
                result.Follow.NotDownloaded = Math.Max(0, result.Follow.CloudTotal - syncedAuthors);
                result.Follow.LocalVideoCount = followVideos.Count;
            }

            // 合集 / 短剧：抖音端清单总数来自本地已同步的合集/短剧目录（基础数据同步任务维护 Total），
            // 本地已下载数量按视频主类型和分类关联去重统计，同一作品跨分类只算一次。
            async Task FillCategoryProgressAsync(DouyinCloudListStatsDto target, VideoTypeEnum type)
            {
                var categories = await _db.Queryable<DouyinCollectCate>()
                    .Where(x => x.CookieId == cookie.Id && x.CateType == type)
                    .ToListAsync();
                var cateKeys = categories
                    .SelectMany(x => new[] { x.Id, x.XId })
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .ToHashSet(StringComparer.Ordinal);
                var downloaded = downloadedVideos.Values
                    .Where(v => MatchesCategory(v, type, cateKeys))
                    .Select(v => v.Id)
                    .Distinct(StringComparer.Ordinal)
                    .Count();
                var cloudTotal = categories.Sum(x => Math.Max(0, x.Total));
                target.CloudTotal = Math.Max(cloudTotal, downloaded);
                target.Downloaded = downloaded;
                target.NotDownloaded = Math.Max(0, target.CloudTotal - downloaded);
            }
            await FillCategoryProgressAsync(result.Mix, VideoTypeEnum.dy_mix);
            await FillCategoryProgressAsync(result.Series, VideoTypeEnum.dy_series);

            if (favorite.error == null)
            {
                result.StaleVideos.AddRange(local
                    .Where(x => x.ViedoType == VideoTypeEnum.dy_favorite && Downloaded(x) && !string.IsNullOrWhiteSpace(x.AwemeId) && !favorite.items.ContainsKey(x.AwemeId))
                    .Select(ToStaleDto));
            }
            if (collect.error == null)
            {
                result.StaleVideos.AddRange(local
                    .Where(x => (x.ViedoType == VideoTypeEnum.dy_collects || x.ViedoType == VideoTypeEnum.dy_custom_collect) && Downloaded(x) && !string.IsNullOrWhiteSpace(x.AwemeId) && !collect.items.ContainsKey(x.AwemeId))
                    .Select(ToStaleDto));
            }
            if (following.error == null)
            {
                result.StaleVideos.AddRange(local
                    .Where(x => x.ViedoType == VideoTypeEnum.dy_follows && Downloaded(x) && !string.IsNullOrWhiteSpace(x.AuthorId)
                        && !following.uidSet.Contains(x.AuthorId) && !following.secSet.Contains(x.AuthorId))
                    .Select(ToStaleDto));
            }
            result.StaleVideos = result.StaleVideos
                .GroupBy(x => x.Id)
                .Select(g => g.First())
                .OrderByDescending(x => x.SyncTime)
                .ToList();
            result.StaleFavorite = result.StaleVideos.Count(x => x.Type == DouyinFeedTypes.Favorite);
            result.StaleCollect = result.StaleVideos.Count(x => x.Type == DouyinFeedTypes.Collect);
            result.StaleFollow = result.StaleVideos.Count(x => x.Type == DouyinFeedTypes.Follow);
            result.Warning = warnings.Count > 0 ? string.Join("；", warnings) : null;
            CloudOverviewCache[cacheKey] = (DateTime.Now, result);
            return result;
        }

        private static DouyinCloudStaleVideoDto ToStaleDto(DouyinVideo x)
        {
            var type = DouyinFeedTypes.FromVideoType(x.ViedoType);
            return new DouyinCloudStaleVideoDto
            {
                Id = x.Id,
                AwemeId = x.AwemeId,
                Title = x.VideoTitle,
                Author = x.Author,
                AuthorId = x.AuthorId,
                Type = type,
                TypeName = DouyinFeedTypes.GetName(type),
                CreateTime = x.CreateTime,
                SyncTime = x.SyncTime
            };
        }

        private async Task<(Dictionary<string, Aweme> items, string error)> FetchCloudAwemeItemsAsync(DouyinCookie cookie, bool favorite, CancellationToken ct)
        {
            var items = new Dictionary<string, Aweme>(StringComparer.Ordinal);
            if (string.IsNullOrWhiteSpace(cookie.Cookies)) return (items, "账号 Cookie 为空");
            if (favorite && string.IsNullOrWhiteSpace(cookie.SecUserId)) return (items, "账号缺少 sec_user_id，请重新扫码登录");

            var cursor = "0";
            var seenCursor = new HashSet<string>(StringComparer.Ordinal);
            for (var page = 0; page < MaxCloudPages; page++)
            {
                ct.ThrowIfCancellationRequested();
                if (!seenCursor.Add(cursor)) break;
                var data = favorite
                    ? await _http.SyncFavoriteVideos(CloudPageSize.ToString(), cursor, cookie.SecUserId, cookie.Cookies)
                    : await _http.SyncCollectVideos(cursor, CloudPageSize.ToString(), cookie.Cookies);
                if (data == null) return (items, page == 0 ? "读取失败，可能是抖音登录已失效或网络异常" : null);
                if (data.StatusCode != 0 && page == 0) return (items, $"抖音接口返回异常状态 {data.StatusCode}");
                var list = data.AwemeList ?? new List<Aweme>();
                if (list.Count == 0) break;
                foreach (var item in list)
                {
                    if (!string.IsNullOrWhiteSpace(item?.AwemeId) && !items.ContainsKey(item.AwemeId))
                        items[item.AwemeId] = item;
                }
                var next = data.Cursor ?? data.MaxCursor ?? "0";
                if (data.HasMore != 1 || string.IsNullOrWhiteSpace(next) || next == cursor) break;
                cursor = next;
                try { await Task.Delay(180, ct); } catch (OperationCanceledException) { throw; }
            }
            return (items, null);
        }

        private async Task<(HashSet<string> uidSet, HashSet<string> secSet, string error)> FetchCloudFollowingIdsAsync(DouyinCookie cookie, CancellationToken ct)
        {
            var uidSet = new HashSet<string>(StringComparer.Ordinal);
            var secSet = new HashSet<string>(StringComparer.Ordinal);
            if (string.IsNullOrWhiteSpace(cookie.SecUserId)) return (uidSet, secSet, "账号缺少 sec_user_id，请重新扫码登录");
            var offset = "0";
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var page = 0; page < 80; page++)
            {
                ct.ThrowIfCancellationRequested();
                if (!seen.Add(offset)) break;
                var data = await _http.GetRelationPageAsync(false, offset, "50", cookie.SecUserId, cookie.Cookies);
                if (!string.IsNullOrWhiteSpace(data.Error)) return (uidSet, secSet, page == 0 ? data.Error : null);
                foreach (var u in data.Users)
                {
                    if (!string.IsNullOrWhiteSpace(u.UperId)) uidSet.Add(u.UperId);
                    if (!string.IsNullOrWhiteSpace(u.SecUid)) secSet.Add(u.SecUid);
                }
                if (!data.HasMore || data.Users.Count == 0 || data.NextOffset == offset) break;
                offset = data.NextOffset;
                await Task.Delay(100, ct);
            }
            return (uidSet, secSet, null);
        }

        /// <summary>重置喜欢或收藏的历史补齐进度，让下一轮同步重新从头核对，补齐历史上漏掉的最后几条作品</summary>
        public async Task<bool> ResetBackfillProgressAsync(string cookieId, string type, CancellationToken ct = default)
        {
            var query = _db.Queryable<DouyinCookie>().Where(x => x.Cookies != null && x.Cookies != "");
            if (!string.IsNullOrWhiteSpace(cookieId)) query = query.Where(x => x.Id == cookieId);
            var cookie = await query.OrderBy(x => x.Id).FirstAsync();
            if (cookie == null) throw new ArgumentException("未找到可用的抖音账号");
            var favorite = string.Equals(type, "favorite", StringComparison.OrdinalIgnoreCase);
            if (favorite)
            {
                cookie.FavoritePageCursor = null;
                cookie.FavoriteBoundaryAwemeId = null;
                cookie.FavoriteBackfillCompleted = false;
            }
            else
            {
                cookie.CollectPageCursor = null;
                cookie.CollectBoundaryAwemeId = null;
                cookie.CollectBackfillCompleted = false;
            }
            await _db.Updateable(cookie).UpdateColumns(x => new
            {
                x.FavoritePageCursor,
                x.FavoriteBoundaryAwemeId,
                x.FavoriteBackfillCompleted,
                x.CollectPageCursor,
                x.CollectBoundaryAwemeId,
                x.CollectBackfillCompleted
            }).ExecuteCommandAsync();
            CloudOverviewCache.Clear();
            return true;
        }

        #endregion

        #region 刷视频 / 随机复习

        private static string ScopeKey(string cookieId, string authorId, string type, string collectionId = null, string keyword = null)
        {
            var c = string.IsNullOrWhiteSpace(cookieId) ? "all" : cookieId.Trim();
            var a = string.IsNullOrWhiteSpace(authorId) ? "all" : authorId.Trim();
            var t = string.IsNullOrWhiteSpace(type) ? "all" : type.Trim().ToLowerInvariant();
            var g = string.IsNullOrWhiteSpace(collectionId) ? "all" : collectionId.Trim();
            var k = string.IsNullOrWhiteSpace(keyword) ? "all" : keyword.Trim().ToLowerInvariant();
            return $"c:{c}|a:{a}|t:{t}|g:{g}|q:{k}";
        }

        private static DouyinFeedRequestDto BuildReviewFeedRequest(
            string cookieId, string authorId, string type, string collectionId, string keyword)
        {
            return new DouyinFeedRequestDto
            {
                CookieId = cookieId,
                AuthorId = authorId,
                Type = type,
                CollectionId = collectionId,
                Keyword = keyword
            };
        }

        private static List<string> ParseQueue(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return new List<string>();
            try { return JsonConvert.DeserializeObject<List<string>>(json) ?? new List<string>(); }
            catch { return new List<string>(); }
        }

        private static List<string> ShuffleIds(IEnumerable<string> ids)
        {
            var list = ids.Distinct().ToList();
            var rng = new Random(Guid.NewGuid().GetHashCode());
            for (var i = list.Count - 1; i > 0; i--)
            {
                var j = rng.Next(i + 1);
                (list[i], list[j]) = (list[j], list[i]);
            }
            return list;
        }

        private static string? NullIfEmpty(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

        public async Task<DouyinReviewStartResultDto> StartReviewAsync(DouyinReviewStartRequestDto dto, CancellationToken ct = default)
        {
            dto ??= new DouyinReviewStartRequestDto();
            dto.Limit = Math.Clamp(dto.Limit <= 0 ? 30 : dto.Limit, 1, 60);
            var cookieId = NullIfEmpty(dto.CookieId);
            var authorId = NullIfEmpty(dto.AuthorId);
            var type = NullIfEmpty(dto.Type);
            var collectionId = NullIfEmpty(dto.CollectionId);
            var keyword = NullIfEmpty(dto.Keyword);
            var key = ScopeKey(cookieId, authorId, type, collectionId, keyword);

            await ReviewQueueLock.WaitAsync(ct);
            try
            {
                var ids = await _videoRepository.GetFeedIdsAsync(
                    BuildReviewFeedRequest(cookieId, authorId, type, collectionId, keyword));
                var available = ids.ToHashSet(StringComparer.Ordinal);
                var state = await _db.Queryable<DouyinReviewState>().InSingleAsync(key);
                var queue = state == null ? new List<string>() : ParseQueue(state.QueueIds);
                var hadState = state != null && queue.Count > 0;
                queue = queue.Where(available.Contains).Distinct().ToList();

                if (state == null) state = new DouyinReviewState { Id = key, Cycle = 0 };
                state.CookieId = cookieId;
                state.AuthorId = authorId;
                state.Type = type;

                if (dto.NewCycle || !hadState || queue.Count == 0)
                {
                    queue = ids.Distinct().ToList();
                    state.Cycle = Math.Max(1, state.Cycle + (hadState || dto.NewCycle ? 1 : 0));
                    if (!hadState && !dto.NewCycle) state.Cycle = Math.Max(1, state.Cycle);
                    state.CurrentIndex = 0;
                    state.CurrentVideoId = queue.FirstOrDefault();
                    state.PositionSeconds = 0;
                }
                else
                {
                    var existing = queue.ToHashSet(StringComparer.Ordinal);
                    var added = ids.Where(id => !existing.Contains(id)).ToList();
                    if (added.Count > 0) queue.AddRange(added);

                    if (!string.IsNullOrWhiteSpace(state.CurrentVideoId) && queue.Contains(state.CurrentVideoId))
                        state.CurrentIndex = queue.IndexOf(state.CurrentVideoId);
                    if (state.CurrentIndex < 0) state.CurrentIndex = 0;
                    if (state.CurrentIndex >= queue.Count)
                    {
                        // 上一轮已经全部复习完：按发布时间从早到晚重新排队开始下一轮
                        queue = ids.Distinct().ToList();
                        state.Cycle = Math.Max(1, state.Cycle + 1);
                        state.CurrentIndex = 0;
                        state.CurrentVideoId = queue.FirstOrDefault();
                        state.PositionSeconds = 0;
                    }
                    else if (state.CurrentVideoId != queue[state.CurrentIndex])
                    {
                        state.CurrentVideoId = queue[state.CurrentIndex];
                        state.PositionSeconds = 0;
                    }
                }
                if (queue.Count == 0)
                {
                    return new DouyinReviewStartResultDto { Total = 0, Items = new List<DouyinFeedItemDto>() };
                }
                state.QueueIds = JsonConvert.SerializeObject(queue);
                state.UpdatedAt = DateTime.Now;
                if (await _db.Queryable<DouyinReviewState>().InSingleAsync(key) == null)
                    await _db.Insertable(state).ExecuteCommandAsync();
                else
                    await _db.Updateable(state).ExecuteCommandAsync();

                var startIndex = Math.Clamp(state.CurrentIndex, 0, queue.Count - 1);
                state.CurrentIndex = startIndex;
                state.CurrentVideoId = queue[startIndex];
                var pageIds = queue.Skip(startIndex).Take(dto.Limit).ToList();
                var items = await MapFeedItemsAsync(pageIds);
                return new DouyinReviewStartResultDto
                {
                    Items = items,
                    Total = queue.Count,
                    StartIndex = startIndex,
                    StartTime = state.PositionSeconds > 0 ? state.PositionSeconds : 0,
                    HasMore = startIndex + pageIds.Count < queue.Count,
                    Cycle = state.Cycle,
                    ReviewedCount = startIndex,
                    CurrentIndex = startIndex,
                    CurrentVideoId = state.CurrentVideoId,
                    PositionSeconds = state.PositionSeconds
                };
            }
            finally { ReviewQueueLock.Release(); }
        }

        public async Task<DouyinReviewMoreResultDto> GetReviewMoreAsync(DouyinReviewMoreRequestDto dto, CancellationToken ct = default)
        {
            dto ??= new DouyinReviewMoreRequestDto();
            dto.Limit = Math.Clamp(dto.Limit <= 0 ? 30 : dto.Limit, 1, 60);
            var cookieId = NullIfEmpty(dto.CookieId);
            var authorId = NullIfEmpty(dto.AuthorId);
            var type = NullIfEmpty(dto.Type);
            var collectionId = NullIfEmpty(dto.CollectionId);
            var keyword = NullIfEmpty(dto.Keyword);
            var key = ScopeKey(cookieId, authorId, type, collectionId, keyword);
            var state = await _db.Queryable<DouyinReviewState>().InSingleAsync(key);
            var queue = state == null ? new List<string>() : ParseQueue(state.QueueIds);
            var offset = Math.Clamp(dto.Offset, 0, queue.Count);
            var pageIds = queue.Skip(offset).Take(dto.Limit).ToList();
            return new DouyinReviewMoreResultDto
            {
                Items = await MapFeedItemsAsync(pageIds),
                Total = queue.Count,
                Offset = offset,
                HasMore = offset + pageIds.Count < queue.Count
            };
        }

        public async Task SaveReviewProgressAsync(DouyinReviewProgressRequestDto dto, CancellationToken ct = default)
        {
            if (dto == null || string.IsNullOrWhiteSpace(dto.VideoId)) return;
            var cookieId = NullIfEmpty(dto.CookieId);
            var authorId = NullIfEmpty(dto.AuthorId);
            var type = NullIfEmpty(dto.Type);
            var collectionId = NullIfEmpty(dto.CollectionId);
            var keyword = NullIfEmpty(dto.Keyword);
            var key = ScopeKey(cookieId, authorId, type, collectionId, keyword);
            await ReviewQueueLock.WaitAsync(ct);
            try
            {
                var state = await _db.Queryable<DouyinReviewState>().InSingleAsync(key);
                if (state == null) return;
                var queue = ParseQueue(state.QueueIds);
                if (queue.Count == 0) return;
                var index = dto.Index >= 0 && dto.Index < queue.Count && queue[dto.Index] == dto.VideoId
                    ? dto.Index
                    : queue.IndexOf(dto.VideoId);
                if (index < 0) index = Math.Clamp(state.CurrentIndex, 0, queue.Count - 1);
                state.CurrentIndex = index;
                state.CurrentVideoId = dto.VideoId;
                state.PositionSeconds = Math.Max(0, dto.PositionSeconds);
                state.UpdatedAt = DateTime.Now;
                await _db.Updateable(state).ExecuteCommandAsync();
            }
            finally { ReviewQueueLock.Release(); }
        }

        public async Task<DouyinReviewStatusDto> GetReviewStatusAsync(
            string cookieId, string authorId, string type, string collectionId = null, string keyword = null)
        {
            var c = NullIfEmpty(cookieId);
            var a = NullIfEmpty(authorId);
            var t = NullIfEmpty(type);
            var g = NullIfEmpty(collectionId);
            var q = NullIfEmpty(keyword);
            var state = await _db.Queryable<DouyinReviewState>().InSingleAsync(ScopeKey(c, a, t, g, q));
            if (state == null) return new DouyinReviewStatusDto();
            var queue = ParseQueue(state.QueueIds);
            if (queue.Count == 0) return new DouyinReviewStatusDto();
            var index = Math.Clamp(state.CurrentIndex, 0, queue.Count - 1);
            return new DouyinReviewStatusDto
            {
                Total = queue.Count,
                CurrentIndex = index,
                ReviewedCount = index,
                CurrentVideoId = queue[index],
                PositionSeconds = state.PositionSeconds,
                Cycle = state.Cycle
            };
        }

        private async Task<List<DouyinFeedItemDto>> MapFeedItemsAsync(List<string> ids)
        {
            if (ids == null || ids.Count == 0) return new List<DouyinFeedItemDto>();
            var rows = await _videoRepository.GetByIds(ids);
            var byId = rows.ToDictionary(x => x.Id);
            var membershipRows = await _db.Queryable<DouyinVideoCategory>()
                .Where(x => ids.Contains(x.VideoId))
                .Select(x => new DouyinVideoCategory { VideoId = x.VideoId, Type = x.Type })
                .ToListAsync();
            var byVideoTypes = membershipRows.GroupBy(x => x.VideoId)
                .ToDictionary(g => g.Key, g => g.Select(x => x.Type).Distinct().ToList());
            return ids.Where(byId.ContainsKey).Select(id =>
            {
                var video = byId[id];
                var type = DouyinFeedTypes.FromVideoType(video.ViedoType);
                var names = DouyinVideoService.BuildVisibleTypeNames(video.ViedoType, byVideoTypes.TryGetValue(video.Id, out var extra) ? extra : null);
                return new DouyinFeedItemDto
                {
                    Id = video.Id,
                    Title = video.VideoTitle,
                    Author = video.Author,
                    AuthorId = video.AuthorId,
                    Type = type,
                    TypeName = DouyinFeedTypes.GetName(type),
                    TypeNames = names,
                    CreateTime = video.CreateTime,
                    SyncTime = video.SyncTime,
                    Resolution = video.Resolution,
                    FileSize = video.FileSize,
                    IsImagePost = video.IsMergeVideo == 1
                };
            }).ToList();
        }

        #endregion
    }
}
