using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using dy.net.extension;
using dy.net.model.entity;
using dy.net.model.response;
using dy.net.utils;
using Serilog;
using SqlSugar;

namespace dy.net.service
{
    public sealed class SparkTargetDto
    {
        public string Id { get; set; }
        public string CookieId { get; set; }
        public string FriendName { get; set; }
        public bool Enabled { get; set; }
        public string LastSentDate { get; set; }
        public string LastAttemptDate { get; set; }
        public string LastStatus { get; set; }
        public string LastMessage { get; set; }
        public string LastError { get; set; }
        public DateTime? LastAttemptAt { get; set; }
        public DateTime CreatedAt { get; set; }
        public bool SentToday { get; set; }
    }

    public sealed class SparkSuccessLogDto
    {
        public string Id { get; set; }
        public string TargetId { get; set; }
        public string FriendName { get; set; }
        public string Message { get; set; }
        public string SentDate { get; set; }
        public DateTime SentAt { get; set; }
    }

    public sealed class SparkMutualFriendDto
    {
        public string FriendName { get; set; }
        public string RemarkName { get; set; }
        public string UniqueId { get; set; }
        public string AvatarUrl { get; set; }
        public string SecUid { get; set; }
        public string Uid { get; set; }
        public bool IsAdded { get; set; }
    }

    public sealed class SparkMutualResult
    {
        public List<SparkMutualFriendDto> List { get; set; } = new();
        public int TotalFollowing { get; set; }
        public int MutualCount { get; set; }
        public bool UsedFollowerList { get; set; }
        public string Warning { get; set; }
    }

    public class SparkConfigDto
    {
        public string Id { get; set; }
        public bool Enabled { get; set; }
        public string StartTime { get; set; } = "08:00";
        public string EndTime { get; set; } = "22:00";
        public string MessageVariants { get; set; }
        public int IntervalMinSeconds { get; set; } = 15;
        public int IntervalMaxSeconds { get; set; } = 45;
        public bool RandomOrder { get; set; } = true;
        public string LastRunDate { get; set; }
        public DateTime? LastRunAt { get; set; }
        public string LastRunSummary { get; set; }
        public string LastError { get; set; }
        public bool Running { get; set; }
    }

    [ServiceLifetime(Microsoft.Extensions.DependencyInjection.ServiceLifetime.Singleton)]
    public sealed class DouyinSparkService
    {
        private static string CurrentVersion => AppVersion.Number;

        private const string DefaultMessages = "续个火花🔥\n今天也来续个火花啦";
        private static readonly ConcurrentDictionary<string, byte> RunningCookies = new();
        private static readonly Regex TimePattern = new(@"^([01]\d|2[0-3]):[0-5]\d$", RegexOptions.Compiled);
        private sealed class MutualCacheEntry
        {
            public DateTime At { get; set; }
            public List<SparkMutualFriendDto> List { get; set; } = new();
            public int TotalFollowing { get; set; }
            public bool UsedFollowerList { get; set; }
            public string Warning { get; set; }
        }

        private static readonly ConcurrentDictionary<string, MutualCacheEntry> MutualCache = new();
        private readonly IServiceScopeFactory _scopes;
        private readonly DouyinSparkSender _sender;

        public DouyinSparkService(IServiceScopeFactory scopes, DouyinSparkSender sender)
        {
            _scopes = scopes;
            _sender = sender;
        }

        public static string Today => DateTime.Now.ToString("yyyy-MM-dd");

        public async Task<List<object>> GetAccountsAsync()
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ISqlSugarClient>();
            var list = await db.Queryable<DouyinCookie>().OrderBy(x => x.UserName).ToListAsync();
            return list.Select(c => (object)new
            {
                id = c.Id,
                userName = string.IsNullOrWhiteSpace(c.UserName) ? "抖音账号" : c.UserName,
                myUserId = c.MyUserId,
                status = c.Status,
                hasCookie = !string.IsNullOrWhiteSpace(c.Cookies)
            }).ToList();
        }

        public async Task<SparkConfigDto> GetConfigAsync(string cookieId)
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ISqlSugarClient>();
            var cfg = await db.Queryable<DouyinSparkConfig>().InSingleAsync(cookieId);
            if (cfg == null)
            {
                cfg = new DouyinSparkConfig
                {
                    Id = cookieId, Enabled = false, StartTime = "08:00", EndTime = "22:00",
                    MessageVariants = DefaultMessages, IntervalMinSeconds = 15, IntervalMaxSeconds = 45, RandomOrder = true
                };
            }
            if (string.IsNullOrWhiteSpace(cfg.MessageVariants)) cfg.MessageVariants = DefaultMessages;
            return ToDto(cfg);
        }

        public async Task<SparkConfigDto> SaveConfigAsync(string cookieId, SparkConfigDto input)
        {
            if (string.IsNullOrWhiteSpace(cookieId)) throw new ArgumentException("请先选择抖音账号");
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ISqlSugarClient>();
            if (!await db.Queryable<DouyinCookie>().Where(x => x.Id == cookieId).AnyAsync())
                throw new ArgumentException("所选抖音账号不存在");
            var start = (input?.StartTime ?? "08:00").Trim();
            var end = (input?.EndTime ?? "22:00").Trim();
            if (!TimePattern.IsMatch(start) || !TimePattern.IsMatch(end))
                throw new ArgumentException("时间格式应为 HH:mm，例如 08:00");
            var variants = (input?.MessageVariants ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n')
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
            if (variants.Count == 0) throw new ArgumentException("请至少填写一条消息模板");
            if (variants.Count > 20) throw new ArgumentException("消息模板最多 20 条");
            if (variants.Any(x => x.Length > 200)) throw new ArgumentException("单条消息模板不能超过 200 字");
            var normalized = string.Join("\n", variants);
            if (normalized.Length > 2000) throw new ArgumentException("消息模板总长度过长");
            var min = Math.Clamp(input?.IntervalMinSeconds ?? 15, 5, 300);
            var max = Math.Clamp(input?.IntervalMaxSeconds ?? 45, min, 300);
            var cfg = await db.Queryable<DouyinSparkConfig>().InSingleAsync(cookieId);
            if (cfg == null)
            {
                cfg = new DouyinSparkConfig { Id = cookieId };
                Apply(cfg, input, start, end, normalized, min, max);
                await db.Insertable(cfg).ExecuteCommandAsync();
            }
            else
            {
                Apply(cfg, input, start, end, normalized, min, max);
                await db.Updateable(cfg).ExecuteCommandAsync();
            }
            return ToDto(cfg);
        }

        private static void Apply(DouyinSparkConfig cfg, SparkConfigDto input, string start, string end, string variants, int min, int max)
        {
            cfg.Enabled = input?.Enabled ?? false;
            cfg.StartTime = start;
            cfg.EndTime = end;
            cfg.MessageVariants = variants;
            cfg.IntervalMinSeconds = min;
            cfg.IntervalMaxSeconds = max;
            cfg.RandomOrder = input?.RandomOrder ?? true;
        }

        private static SparkConfigDto ToDto(DouyinSparkConfig cfg) => new()
        {
            Id = cfg.Id, Enabled = cfg.Enabled, StartTime = cfg.StartTime ?? "08:00", EndTime = cfg.EndTime ?? "22:00",
            MessageVariants = cfg.MessageVariants, IntervalMinSeconds = cfg.IntervalMinSeconds,
            IntervalMaxSeconds = cfg.IntervalMaxSeconds, RandomOrder = cfg.RandomOrder,
            LastRunDate = cfg.LastRunDate, LastRunAt = cfg.LastRunAt, LastRunSummary = cfg.LastRunSummary,
            LastError = cfg.LastError, Running = RunningCookies.ContainsKey(cfg.Id)
        };

        public async Task<List<SparkTargetDto>> GetTargetsAsync(string cookieId)
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ISqlSugarClient>();
            var today = Today;
            var list = await db.Queryable<DouyinSparkTarget>()
                .Where(x => x.CookieId == cookieId).OrderBy(x => x.CreatedAt).OrderBy(x => x.Id).ToListAsync();
            return list.Select(t => new SparkTargetDto
            {
                Id = t.Id, CookieId = t.CookieId, FriendName = t.FriendName, Enabled = t.Enabled,
                LastSentDate = t.LastSentDate, LastAttemptDate = t.LastAttemptDate, LastStatus = t.LastStatus,
                LastMessage = t.LastMessage, LastError = t.LastError, LastAttemptAt = t.LastAttemptAt,
                CreatedAt = t.CreatedAt, SentToday = t.LastSentDate == today
            }).ToList();
        }

        public async Task<SparkTargetDto> AddTargetAsync(string cookieId, string friendName)
        {
            if (string.IsNullOrWhiteSpace(cookieId)) throw new ArgumentException("请先选择抖音账号");
            var name = Regex.Replace((friendName ?? string.Empty).Replace('\u00a0', ' ').Trim(), @"\s+", " ");
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("请输入好友昵称或备注名");
            if (name.Length > 100) throw new ArgumentException("好友昵称不能超过 100 字");
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ISqlSugarClient>();
            if (!await db.Queryable<DouyinCookie>().Where(x => x.Id == cookieId).AnyAsync())
                throw new ArgumentException("所选抖音账号不存在");
            var exists = await db.Queryable<DouyinSparkTarget>().Where(x => x.CookieId == cookieId).ToListAsync();
            if (exists.Any(x => string.Equals(x.FriendName, name, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("这个好友已经添加过了");
            var target = new DouyinSparkTarget
            {
                Id = Guid.NewGuid().ToString("N"), CookieId = cookieId, FriendName = name,
                Enabled = true, LastStatus = "pending", CreatedAt = DateTime.Now
            };
            await db.Insertable(target).ExecuteCommandAsync();
            return new SparkTargetDto
            {
                Id = target.Id, CookieId = target.CookieId, FriendName = target.FriendName, Enabled = true,
                LastStatus = "pending", CreatedAt = target.CreatedAt
            };
        }

        /// <summary>
        /// 查找当前账号的互关好友（我关注的人中，同时关注了我的人），支持按昵称或抖音号搜索。
        /// 结果缓存 3 分钟，避免频繁调用抖音接口触发风控。
        /// </summary>
        public async Task<SparkMutualResult> GetMutualFriendsAsync(string cookieId, string keyword, bool refresh, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(cookieId)) throw new ArgumentException("请先选择抖音账号");
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ISqlSugarClient>();
            var cookie = await db.Queryable<DouyinCookie>().InSingleAsync(cookieId);
            if (cookie == null) throw new ArgumentException("所选抖音账号不存在");
            if (string.IsNullOrWhiteSpace(cookie.Cookies)) throw new ArgumentException("当前账号还没有 Cookie，请先到抖音授权页扫码登录");
            if (string.IsNullOrWhiteSpace(cookie.SecUserId)) throw new ArgumentException("当前账号缺少 sec_user_id，请到抖音授权页重新扫码登录后再试");

            var kw = (keyword ?? string.Empty).Trim();
            MutualCacheEntry entry = null;
            if (!refresh && MutualCache.TryGetValue(cookieId, out var cached) && (DateTime.Now - cached.At).TotalMinutes < 3)
                entry = cached;
            if (entry == null)
            {
                entry = await BuildMutualCacheAsync(scope.ServiceProvider.GetRequiredService<DouyinHttpClientService>(), cookie, ct);
                MutualCache[cookieId] = entry;
            }

            var targets = await db.Queryable<DouyinSparkTarget>().Where(x => x.CookieId == cookieId).ToListAsync();
            var addedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in targets)
            {
                addedNames.Add(NormalizeFriendName(t.FriendName));
            }
            foreach (var t in targets)
            {
                var hit = entry.List.FirstOrDefault(x => NamesMatch(x.FriendName, t.FriendName) || NamesMatch(x.RemarkName, t.FriendName));
                if (hit != null)
                {
                    addedNames.Add(NormalizeFriendName(hit.FriendName));
                    if (!string.IsNullOrWhiteSpace(hit.RemarkName)) addedNames.Add(NormalizeFriendName(hit.RemarkName));
                }
            }
            var list = entry.List.Select(x => new SparkMutualFriendDto
            {
                FriendName = x.FriendName,
                RemarkName = x.RemarkName,
                UniqueId = x.UniqueId,
                AvatarUrl = x.AvatarUrl,
                SecUid = x.SecUid,
                Uid = x.Uid,
                IsAdded = addedNames.Contains(NormalizeFriendName(x.FriendName))
                    || (!string.IsNullOrWhiteSpace(x.RemarkName) && addedNames.Contains(NormalizeFriendName(x.RemarkName)))
            }).ToList();
            if (!string.IsNullOrEmpty(kw))
            {
                list = list.Where(x => (x.FriendName ?? string.Empty).Contains(kw, StringComparison.OrdinalIgnoreCase)
                    || (x.RemarkName ?? string.Empty).Contains(kw, StringComparison.OrdinalIgnoreCase)
                    || (x.UniqueId ?? string.Empty).Contains(kw, StringComparison.OrdinalIgnoreCase)).ToList();
            }
            return new SparkMutualResult
            {
                List = list,
                TotalFollowing = entry.TotalFollowing,
                MutualCount = entry.List.Count,
                UsedFollowerList = entry.UsedFollowerList,
                Warning = entry.Warning
            };
        }

        private static string NormalizeFriendName(string value)
            => Regex.Replace((value ?? string.Empty).Replace('\u00a0', ' ').Trim(), @"\s+", " ");

        private static bool NamesMatch(string a, string b)
        {
            static string Loose(string s) => Regex.Replace((s ?? string.Empty).Replace('\u00a0', ' ').Trim(), @"\s+", " ").TrimEnd(' ', '.', '。', '·', '•');
            var x = NormalizeFriendName(a);
            var y = NormalizeFriendName(b);
            return string.Equals(x, y, StringComparison.OrdinalIgnoreCase)
                || string.Equals(Loose(x), Loose(y), StringComparison.OrdinalIgnoreCase);
        }

        private static async Task<MutualCacheEntry> BuildMutualCacheAsync(DouyinHttpClientService http, DouyinCookie cookie, CancellationToken ct)
        {
            const int maxPages = 40;
            const string pageSize = "50";
            var following = new List<FollowingsItem>();
            var seenOffsets = new HashSet<string>(StringComparer.Ordinal);
            var offset = "0";
            var hasMore = true;
            var pages = 0;
            while (hasMore && pages < maxPages)
            {
                ct.ThrowIfCancellationRequested();
                if (!seenOffsets.Add(offset)) break;
                var page = await http.GetRelationPageAsync(false, offset, pageSize, cookie.SecUserId, cookie.Cookies);
                if (!string.IsNullOrWhiteSpace(page.Error)) throw new InvalidOperationException("读取关注列表失败：" + page.Error);
                following.AddRange(page.Users);
                pages++;
                hasMore = page.HasMore;
                if (!hasMore || page.Users.Count == 0) break;
                if (page.NextOffset == offset) break;
                offset = page.NextOffset;
                await Task.Delay(120, ct);
            }

            // 接口返回的 follower_status / follow_status 可直接判断互关；若接口未返回这两个字段，则再用粉丝列表取交集兜底。
            var mutual = following.Where(x => x.FollowerStatus == 1 || x.FollowStatus == 2).ToList();
            var usedFollowerList = false;
            if (mutual.Count == 0 && following.Count > 0)
            {
                usedFollowerList = true;
                var followerSet = new HashSet<string>(StringComparer.Ordinal);
                offset = "0";
                hasMore = true;
                pages = 0;
                seenOffsets.Clear();
                while (hasMore && pages < maxPages)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!seenOffsets.Add(offset)) break;
                    var page = await http.GetRelationPageAsync(true, offset, pageSize, cookie.SecUserId, cookie.Cookies);
                    if (!string.IsNullOrWhiteSpace(page.Error))
                    {
                        // 粉丝列表失败时不直接报错，保留提示，避免完全无法使用互关查找
                        var fallback = following.GroupBy(x => x.SecUid).Select(g => g.First()).Select(ToMutualDto).ToList();
                        return new MutualCacheEntry
                        {
                            At = DateTime.Now, List = fallback, TotalFollowing = following.Count,
                            UsedFollowerList = false,
                            Warning = "读取粉丝列表失败，暂时无法确认是否互关，已列出关注好友供参考：" + page.Error
                        };
                    }
                    foreach (var u in page.Users)
                    {
                        if (!string.IsNullOrWhiteSpace(u.SecUid)) followerSet.Add(u.SecUid);
                        if (!string.IsNullOrWhiteSpace(u.UperId)) followerSet.Add("uid:" + u.UperId);
                    }
                    pages++;
                    hasMore = page.HasMore;
                    if (!hasMore || page.Users.Count == 0) break;
                    if (page.NextOffset == offset) break;
                    offset = page.NextOffset;
                    await Task.Delay(120, ct);
                }
                mutual = following.Where(x => followerSet.Contains(x.SecUid) || (!string.IsNullOrWhiteSpace(x.UperId) && followerSet.Contains("uid:" + x.UperId))).ToList();
            }

            var result = mutual
                .GroupBy(x => x.SecUid ?? x.UperId, StringComparer.Ordinal)
                .Select(g => g.First())
                .Select(ToMutualDto)
                .OrderBy(x => x.FriendName, StringComparer.Ordinal)
                .ToList();
            return new MutualCacheEntry
            {
                At = DateTime.Now,
                List = result,
                TotalFollowing = following.Count,
                UsedFollowerList = usedFollowerList,
                Warning = result.Count == 0 && following.Count > 0
                    ? "没有找到互关好友。若刚互相关注，可稍后点刷新再试；也可以在下方手动输入聊天列表里的备注名。"
                    : null
            };
        }

        private static SparkMutualFriendDto ToMutualDto(FollowingsItem x) => new()
        {
            FriendName = (x.NickName ?? string.Empty).Trim(),
            RemarkName = (x.RemarkName ?? string.Empty).Trim(),
            UniqueId = (x.UniqueId ?? string.Empty).Trim(),
            AvatarUrl = x.Avatar?.UrlList?.FirstOrDefault() ?? string.Empty,
            SecUid = x.SecUid,
            Uid = x.UperId
        };

        public async Task UpdateTargetEnabledAsync(string targetId, bool enabled)
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ISqlSugarClient>();
            var t = await db.Queryable<DouyinSparkTarget>().InSingleAsync(targetId);
            if (t == null) throw new ArgumentException("好友目标不存在");
            if (!enabled && t.LastStatus == "running")
                throw new ArgumentException("该好友正在发送中，请稍后再停用");
            t.Enabled = enabled;
            await db.Updateable(t).UpdateColumns(x => new { x.Enabled }).ExecuteCommandAsync();
        }

        public async Task DeleteTargetAsync(string targetId)
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ISqlSugarClient>();
            var t = await db.Queryable<DouyinSparkTarget>().InSingleAsync(targetId);
            if (t == null) throw new ArgumentException("好友目标不存在");
            if (t.LastStatus == "running" && t.LastAttemptDate == Today)
                throw new ArgumentException("该好友正在发送中，请等待本轮结束后再删除");
            await db.Deleteable<DouyinSparkTarget>().In(t.Id).ExecuteCommandAsync();
        }

        public async Task ResetTargetAsync(string targetId)
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ISqlSugarClient>();
            var t = await db.Queryable<DouyinSparkTarget>().InSingleAsync(targetId);
            if (t == null) throw new ArgumentException("好友目标不存在");
            if (t.LastStatus == "running" && t.LastAttemptDate == Today)
                throw new ArgumentException("该好友正在发送中，请稍候");
            t.LastSentDate = null;
            t.LastAttemptDate = null;
            t.LastStatus = "pending";
            t.LastMessage = null;
            t.LastError = null;
            t.LastAttemptAt = null;
            await db.Updateable(t).ExecuteCommandAsync();
        }

        /// <summary>启动一轮发送（targetId 为空时批量发送今天未发送的启用目标）。</summary>
        public async Task<(bool Started, string Error)> TryStartRunAsync(string cookieId, string targetId, bool singleForce)
        {
            if (string.IsNullOrWhiteSpace(cookieId)) return (false, "请先选择抖音账号");
            using (var scope = _scopes.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<ISqlSugarClient>();
                var cookie = await db.Queryable<DouyinCookie>().InSingleAsync(cookieId);
                if (cookie == null) return (false, "所选抖音账号不存在");
                if (string.IsNullOrWhiteSpace(cookie.Cookies)) return (false, "该抖音账号还没有 Cookie，请先到抖音授权页扫码登录");
                if (!string.IsNullOrWhiteSpace(targetId))
                {
                    var t = await db.Queryable<DouyinSparkTarget>().InSingleAsync(targetId);
                    if (t == null || t.CookieId != cookieId) return (false, "好友目标不存在");
                    if (!singleForce && !t.Enabled) return (false, "该好友目标已停用");
                }
                else
                {
                    var today = Today;
                    var has = await db.Queryable<DouyinSparkTarget>()
                        .Where(x => x.CookieId == cookieId && x.Enabled && (x.LastSentDate == null || x.LastSentDate != today))
                        .AnyAsync();
                    if (!has) return (false, "没有需要发送的好友（已发送或已停用的会跳过）");
                }
            }
            if (!RunningCookies.TryAdd(cookieId, 0))
                return (false, "该账号正在发送中，请稍候");
            _ = Task.Run(() => RunBatchCoreAsync(cookieId, targetId, singleForce));
            await Task.CompletedTask;
            return (true, null);
        }

        private async Task RunBatchCoreAsync(string cookieId, string targetId, bool singleForce)
        {
            var isBatch = string.IsNullOrWhiteSpace(targetId);
            try
            {
                using var scope = _scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ISqlSugarClient>();
                var cookie = await db.Queryable<DouyinCookie>().InSingleAsync(cookieId);
                if (cookie == null || string.IsNullOrWhiteSpace(cookie.Cookies)) return;
                var cfg = await db.Queryable<DouyinSparkConfig>().InSingleAsync(cookieId);
                var today = Today;
                var now = DateTime.Now;

                List<DouyinSparkTarget> targets;
                if (!string.IsNullOrWhiteSpace(targetId))
                    targets = await db.Queryable<DouyinSparkTarget>().Where(x => x.Id == targetId && x.CookieId == cookieId).ToListAsync();
                else
                {
                    targets = await db.Queryable<DouyinSparkTarget>()
                        .Where(x => x.CookieId == cookieId && x.Enabled && (x.LastSentDate == null || x.LastSentDate != today))
                        .ToListAsync();
                    if (cfg?.RandomOrder ?? true)
                        targets = targets.OrderBy(_ => Random.Shared.Next()).ToList();
                }
                if (targets.Count == 0)
                {
                    if (cfg != null)
                    {
                        cfg.LastError = "没有需要发送的好友";
                        await db.Updateable(cfg).UpdateColumns(x => new { x.LastError }).ExecuteCommandAsync();
                    }
                    return;
                }

                var messages = (cfg?.MessageVariants ?? string.Empty)
                    .Replace("\r\n", "\n").Replace('\r', '\n')
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
                if (messages.Count == 0) messages.Add("续个火花🔥");

                // 目标可能是备注名：从互关/关注列表里找出真实昵称和 sec_uid，聊天搜索失败时还能打开主页私信兜底。
                var mutualInfos = new List<SparkMutualFriendDto>();
                try
                {
                    var mutual = await GetMutualFriendsAsync(cookieId, "", false, ct: CancellationToken.None);
                    mutualInfos = mutual.List;
                }
                catch (Exception ex)
                {
                    Log.Debug(ex, "续火花解析好友备注名失败，继续使用原名称");
                }

                var items = new List<SparkSendItem>();
                foreach (var t in targets)
                {
                    var msg = messages[Random.Shared.Next(messages.Count)];
                    t.LastAttemptDate = today;
                    t.LastAttemptAt = now;
                    t.LastStatus = "running";
                    t.LastMessage = msg;
                    t.LastError = null;
                    var matched = mutualInfos.FirstOrDefault(m => NamesMatch(m.FriendName, t.FriendName) || NamesMatch(m.RemarkName, t.FriendName));
                    var realName = matched?.FriendName;
                    items.Add(new SparkSendItem
                    {
                        TargetId = t.Id,
                        FriendName = t.FriendName,
                        AlternateName = !string.IsNullOrWhiteSpace(realName) && !NamesMatch(realName, t.FriendName) ? realName : null,
                        SecUid = matched?.SecUid,
                        Uid = matched?.Uid,
                        Message = msg
                    });
                }
                await db.Updateable(targets).UpdateColumns(x => new { x.LastAttemptDate, x.LastAttemptAt, x.LastStatus, x.LastMessage, x.LastError }).ExecuteCommandAsync();
                if (cfg != null && isBatch)
                {
                    cfg.LastRunDate = today;
                    cfg.LastRunAt = now;
                    cfg.LastError = null;
                    await db.Updateable(cfg).UpdateColumns(x => new { x.LastRunDate, x.LastRunAt, x.LastError }).ExecuteCommandAsync();
                }

                List<SparkSendOutcome> outcomes;
                using (var runCts = new CancellationTokenSource(TimeSpan.FromMinutes(10)))
                {
                    outcomes = await _sender.SendAsync(cookie.Cookies, items, runCts.Token);
                }
                var outcomeMap = outcomes.GroupBy(x => x.Item.TargetId).ToDictionary(g => g.Key, g => g.Last());
                int success = 0, fail = 0, skipped = 0;
                foreach (var t in targets)
                {
                    outcomeMap.TryGetValue(t.Id, out var outcome);
                    if (outcome?.Skipped == true)
                    {
                        // 今天已经在聊天里聊过：跳过发送，标记今天已处理，后续自动任务不再重复尝试，也不写入成功日记。
                        skipped++;
                        t.LastSentDate = today;
                        t.LastStatus = "skipped";
                        t.LastError = null;
                    }
                    else if (outcome?.Success == true)
                    {
                        success++;
                        t.LastSentDate = today;
                        t.LastStatus = "success";
                        t.LastError = null;
                        try
                        {
                            await db.Insertable(new DouyinSparkSuccessLog
                            {
                                Id = Guid.NewGuid().ToString("N"),
                                CookieId = t.CookieId,
                                TargetId = t.Id,
                                FriendName = t.FriendName,
                                Message = outcome?.Item?.Message ?? t.LastMessage,
                                SentDate = today,
                                SentAt = DateTime.Now
                            }).ExecuteCommandAsync();
                        }
                        catch (Exception logEx) { Log.Warning(logEx, "写入续火花成功日记失败 target={Target}", t.Id); }
                    }
                    else
                    {
                        fail++;
                        t.LastStatus = "failed";
                        t.LastError = Truncate(AppVersion.Display + "：" + (outcome?.Error ?? "发送结果未知"), 500);
                    }
                    t.LastAttemptDate = today;
                    t.LastAttemptAt = DateTime.Now;
                    t.LastMessage = outcome?.Item?.Message ?? t.LastMessage;
                    await db.Updateable(t).UpdateColumns(x => new { x.LastSentDate, x.LastStatus, x.LastError, x.LastAttemptDate, x.LastAttemptAt, x.LastMessage }).ExecuteCommandAsync();
                }
                if (cfg != null && isBatch)
                {
                    cfg.LastRunSummary = skipped > 0 ? $"成功 {success}，今日已聊跳过 {skipped}，失败 {fail}" : $"成功 {success}，失败 {fail}";
                    cfg.LastError = fail > 0 ? Truncate(targets.FirstOrDefault(t => t.LastStatus == "failed")?.LastError, 500) : null;
                    await db.Updateable(cfg).UpdateColumns(x => new { x.LastRunSummary, x.LastError }).ExecuteCommandAsync();
                }
                Log.Information("自动续火花完成 account={CookieId} success={Success} skipped={Skipped} fail={Fail}", cookieId, success, skipped, fail);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "自动续火花执行失败 account={CookieId}", cookieId);
                try
                {
                    using var scope = _scopes.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<ISqlSugarClient>();
                    var cfg = await db.Queryable<DouyinSparkConfig>().InSingleAsync(cookieId);
                    if (cfg != null)
                    {
                        cfg.LastRunSummary = "执行失败";
                        cfg.LastError = Truncate(AppVersion.Display + "：" + ex.Message, 500);
                        await db.Updateable(cfg).UpdateColumns(x => new { x.LastRunSummary, x.LastError }).ExecuteCommandAsync();
                    }
                    var today = Today;
                    await db.Updateable<DouyinSparkTarget>()
                        .SetColumns(x => new DouyinSparkTarget { LastStatus = "failed", LastError = Truncate(AppVersion.Display + "：" + ex.Message, 500) })
                        .Where(x => x.CookieId == cookieId && x.LastStatus == "running" && x.LastAttemptDate == today)
                        .ExecuteCommandAsync();
                }
                catch { }
            }
            finally
            {
                RunningCookies.TryRemove(cookieId, out _);
            }
        }

        public async Task<List<SparkSuccessLogDto>> GetSuccessLogsAsync(string cookieId, int limit = 50)
        {
            if (string.IsNullOrWhiteSpace(cookieId)) return new List<SparkSuccessLogDto>();
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ISqlSugarClient>();
            var take = limit <= 0 ? 50 : Math.Min(limit, 200);
            var list = await db.Queryable<DouyinSparkSuccessLog>()
                .Where(x => x.CookieId == cookieId)
                .OrderByDescending(x => x.SentAt)
                .Take(take)
                .ToListAsync();
            return list.Select(x => new SparkSuccessLogDto
            {
                Id = x.Id, TargetId = x.TargetId, FriendName = x.FriendName, Message = x.Message,
                SentDate = x.SentDate, SentAt = x.SentAt
            }).ToList();
        }

        private static string Truncate(string text, int max)
        {
            if (string.IsNullOrEmpty(text)) return text;
            return text.Length > max ? text[..max] : text;
        }
    }
}
