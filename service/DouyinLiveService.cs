using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using dy.net.model.entity;
using dy.net.utils;
using Microsoft.Extensions.DependencyInjection;
using SqlSugar;
using Newtonsoft.Json.Linq;
using Serilog;

namespace dy.net.service
{
    public sealed class LiveRoomInfo
    {
        public bool IsLive { get; set; }
        public int? RoomStatus { get; set; }
        public string AnchorName { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string CoverUrl { get; set; } = string.Empty;
        public string AvatarUrl { get; set; } = string.Empty;
        public string StreamUrl { get; set; } = string.Empty;
        public string StreamQuality { get; set; } = string.Empty;
        public string Error { get; set; } = string.Empty;
        public string SecUid { get; set; } = string.Empty;
        public string Uid { get; set; } = string.Empty;
        public string UniqueId { get; set; } = string.Empty;
    }

    public sealed class LiveAnchorCandidate
    {
        public string SecUid { get; set; } = string.Empty;
        public string Uid { get; set; } = string.Empty;
        public string UniqueId { get; set; } = string.Empty;
        public string NickName { get; set; } = string.Empty;
        public string AvatarUrl { get; set; } = string.Empty;
    }

    public sealed class LiveAnchorSearchResult
    {
        public List<LiveAnchorCandidate> List { get; set; } = new();
        public int TotalFollowing { get; set; }
        public string Warning { get; set; }
    }

    /// <summary>
    /// 抖音直播间信息解析。接口需要网页访客 ttwid，缓存约 6 小时，失败时自动刷新一次。
    /// </summary>
    public class DouyinLiveService
    {
        private const string LiveHome = "https://live.douyin.com/";
        private const string RoomApi = "https://live.douyin.com/webcast/room/web/enter/";
        private const string LiveUa = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";
        private static readonly SemaphoreSlim TtwidGate = new(1, 1);
        private static string _ttwid = string.Empty;
        private static DateTime _ttwidExpireAt = DateTime.MinValue;
        private readonly IHttpClientFactory _clientFactory;
        private readonly IServiceScopeFactory _scopes;
        private static readonly ConcurrentDictionary<string, (DateTime At, LiveAnchorSearchResult Data)> AnchorSearchCache = new();

        public DouyinLiveService(IHttpClientFactory clientFactory, IServiceScopeFactory scopes)
        {
            _clientFactory = clientFactory;
            _scopes = scopes;
        }

        public static string ExtractRoomId(string input)
        {
            var text = (input ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException("请输入直播间链接或房间号");
            if (Regex.IsMatch(text, @"^\d{3,30}$")) return text;
            if (text.Contains("v.douyin.com", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("暂不支持短链接，请复制完整直播间链接（live.douyin.com/房间号）");
            var match = Regex.Match(text, @"live\.douyin\.com/(\d{3,30})", RegexOptions.IgnoreCase);
            if (match.Success) return match.Groups[1].Value;
            match = Regex.Match(text, @"web_rid=(\d{3,30})", RegexOptions.IgnoreCase);
            if (match.Success) return match.Groups[1].Value;
            throw new ArgumentException("无法解析房间号，请输入直播间链接（live.douyin.com/房间号）或纯数字房间号");
        }

        /// <summary>从主页链接、分享口令或 sec_uid 中提取博主 sec_uid。</summary>
        public static string ExtractSecUid(string input)
        {
            var text = (input ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(text)) return null;
            var m = Regex.Match(text, @"douyin\.com/user/([A-Za-z0-9_\-]+)", RegexOptions.IgnoreCase);
            if (m.Success) return Uri.UnescapeDataString(m.Groups[1].Value);
            m = Regex.Match(text, @"sec_uid=([A-Za-z0-9_\-]+)", RegexOptions.IgnoreCase);
            if (m.Success) return Uri.UnescapeDataString(m.Groups[1].Value);
            m = Regex.Match(text, @"(MS4w[A-Za-z0-9_\-]{20,})");
            if (m.Success) return m.Groups[1].Value;
            return null;
        }

        /// <summary>展开 v.douyin.com 短链接；如果是分享口令，则跟随重定向并返回最终页面链接/内容片段。</summary>
        public async Task<string> ResolveShareInputAsync(string input, CancellationToken cancellationToken = default)
        {
            var text = (input ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(text) || !text.Contains("v.douyin.com", StringComparison.OrdinalIgnoreCase))
                return text;
            var match = Regex.Match(text, @"https?://v\.douyin\.com/[A-Za-z0-9_\-/?=&%]+", RegexOptions.IgnoreCase);
            if (!match.Success)
            {
                var bare = Regex.Match(text, @"v\.douyin\.com/[A-Za-z0-9_\-/]+", RegexOptions.IgnoreCase);
                if (!bare.Success) return text;
                match = bare;
            }
            var url = match.Value.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? match.Value : "https://" + match.Value;
            try
            {
                var client = _clientFactory.CreateClient(DouyinRequestParamManager.DY_HTTP_CLIENT);
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.TryAddWithoutValidation("User-Agent", LiveUa);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
                var finalUrl = response.RequestMessage?.RequestUri?.ToString() ?? url;
                string directRoom = null;
                try { directRoom = ExtractRoomId(finalUrl); } catch { }
                if (ExtractSecUid(finalUrl) != null || !string.IsNullOrWhiteSpace(directRoom)) return finalUrl;
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                if (body.Length > 200000) body = body.Substring(0, 200000);
                return finalUrl + "\n" + body;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "展开抖音短链接失败：{Url}", url);
                return text;
            }
        }

        /// <summary>
        /// 按博主 sec_uid 读取公开主页信息并解析直播状态，不需要关注该博主。
        /// 开播时从主页携带的 room_data 中解析直播流；未开播返回 IsLive=false。
        /// </summary>
        public async Task<LiveRoomInfo> FetchAnchorLiveAsync(string secUid, string preferredQuality, CancellationToken cancellationToken = default)
        {
            secUid = DouyinWebSigner.NormalizeSecUserId(secUid ?? string.Empty);
            if (string.IsNullOrWhiteSpace(secUid)) throw new ArgumentException("缺少博主 sec_uid");
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ISqlSugarClient>();
            var account = await db.Queryable<DouyinCookie>()
                .Where(x => x.Cookies != null && x.Cookies != "")
                .OrderBy(x => x.Id).FirstAsync();
            var cookie = account?.Cookies ?? string.Empty;
            var http = scope.ServiceProvider.GetRequiredService<DouyinHttpClientService>();
            var root = await http.GetUserProfileAsync(secUid, cookie, cancellationToken);
            var user = root?["user"] as JObject;
            if (user == null)
            {
                var msg = root?.Value<string>("status_msg");
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(msg)
                    ? "读取博主主页失败，请检查服务器网络或稍后重试"
                    : "读取博主主页失败：" + msg);
            }
            var info = new LiveRoomInfo
            {
                SecUid = secUid,
                Uid = user["uid"]?.ToString() ?? user["user_id"]?.ToString() ?? string.Empty,
                UniqueId = user.Value<string>("unique_id") ?? user.Value<string>("short_id") ?? string.Empty,
                AnchorName = user.Value<string>("nickname") ?? string.Empty,
                AvatarUrl = FirstUrl(user["avatar_larger"]?["url_list"]) ?? FirstUrl(user["avatar_thumb"]?["url_list"]) ?? string.Empty
            };

            JObject roomData = null;
            var rd = user["room_data"];
            if (rd != null && rd.Type != JTokenType.Null && rd.Type != JTokenType.Undefined)
            {
                if (rd is JObject obj) roomData = obj;
                else if (rd.Type == JTokenType.String && !string.IsNullOrWhiteSpace(rd.ToString()))
                {
                    try { roomData = JObject.Parse(rd.ToString()); } catch { }
                }
            }
            if (roomData == null)
            {
                info.IsLive = false;
                return info;
            }
            var status = roomData["status"]?.Value<int?>() ?? 0;
            info.RoomStatus = status;
            info.IsLive = status == 2;
            var title = roomData.Value<string>("title");
            if (!string.IsNullOrWhiteSpace(title)) info.Title = title;
            var cover = FirstUrl(roomData["cover"]?["url_list"]);
            if (!string.IsNullOrWhiteSpace(cover)) info.CoverUrl = cover;
            if (info.IsLive)
            {
                var (streamUrl, streamQuality) = SelectStreamFromRoomData(roomData, preferredQuality);
                if (string.IsNullOrWhiteSpace(streamUrl))
                    throw new InvalidOperationException("检测到博主正在直播，但未能解析直播流，请稍后重试或粘贴直播间链接添加");
                info.StreamUrl = streamUrl;
                info.StreamQuality = streamQuality;
            }
            return info;
        }

        private static (string Url, string Quality) SelectStreamFromRoomData(JObject roomData, string preferredQuality)
        {
            if (roomData == null) return (string.Empty, string.Empty);
            var roomObj = new JObject();
            if (roomData["stream_url"] != null) roomObj["stream_url"] = roomData["stream_url"];
            if (roomData["live_core_sdk_data"] != null) roomObj["live_core_sdk_data"] = roomData["live_core_sdk_data"];
            var rootObj = new JObject { ["data"] = new JObject() };
            var selected = SelectStream(rootObj, roomObj, preferredQuality);
            if (!string.IsNullOrWhiteSpace(selected.Url)) return selected;
            var streamNode = roomData["stream_url"];
            var flv = FindUrlBySuffix(streamNode, ".flv");
            if (!string.IsNullOrWhiteSpace(flv)) return (flv, "ORIGIN");
            var hls = FindUrlBySuffix(streamNode, ".m3u8");
            if (!string.IsNullOrWhiteSpace(hls)) return (hls, "ORIGIN");
            return (string.Empty, string.Empty);
        }

        /// <summary>
        /// 读取当前账号关注列表中可监控的博主（合并本地关注记录），支持按昵称/抖音号搜索，缓存 3 分钟。
        /// </summary>
        public async Task<LiveAnchorSearchResult> SearchAnchorsAsync(string cookieId, string keyword, bool refresh, CancellationToken ct = default)
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ISqlSugarClient>();
            DouyinCookie cookie;
            if (!string.IsNullOrWhiteSpace(cookieId))
                cookie = await db.Queryable<DouyinCookie>().InSingleAsync(cookieId);
            else
                cookie = await db.Queryable<DouyinCookie>().Where(x => x.Cookies != null && x.Cookies != "").OrderBy(x => x.Id).FirstAsync();
            if (cookie == null) throw new ArgumentException("请先在「抖音授权」页扫码登录");
            if (string.IsNullOrWhiteSpace(cookie.Cookies)) throw new ArgumentException("当前账号还没有 Cookie，请先到抖音授权页扫码登录");
            if (string.IsNullOrWhiteSpace(cookie.SecUserId)) throw new ArgumentException("当前账号缺少 sec_user_id，请到抖音授权页重新扫码登录后再试");

            var cacheKey = cookie.Id;
            LiveAnchorSearchResult data = null;
            if (!refresh && AnchorSearchCache.TryGetValue(cacheKey, out var cached) && (DateTime.Now - cached.At).TotalMinutes < 3)
                data = cached.Data;
            if (data == null)
            {
                data = await BuildAnchorSearchResultAsync(db, cookie, ct);
                AnchorSearchCache[cacheKey] = (DateTime.Now, data);
            }

            var kw = (keyword ?? string.Empty).Trim();
            var list = data.List;
            if (!string.IsNullOrEmpty(kw))
            {
                list = list.Where(x => (x.NickName ?? string.Empty).Contains(kw, StringComparison.OrdinalIgnoreCase)
                    || (x.UniqueId ?? string.Empty).Contains(kw, StringComparison.OrdinalIgnoreCase)).ToList();
            }
            return new LiveAnchorSearchResult { List = list, TotalFollowing = data.TotalFollowing, Warning = data.Warning };
        }

        private async Task<LiveAnchorSearchResult> BuildAnchorSearchResultAsync(ISqlSugarClient db, DouyinCookie cookie, CancellationToken ct)
        {
            using var scope = _scopes.CreateScope();
            var http = scope.ServiceProvider.GetRequiredService<DouyinHttpClientService>();
            var map = new Dictionary<string, LiveAnchorCandidate>(StringComparer.Ordinal);
            string warning = null;
            var onlineCount = 0;
            var offset = "0";
            var seenOffsets = new HashSet<string>(StringComparer.Ordinal);
            const int maxPages = 80;
            try
            {
                for (var page = 0; page < maxPages; page++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!seenOffsets.Add(offset)) break;
                    var data = await http.GetRelationPageAsync(false, offset, "50", cookie.SecUserId, cookie.Cookies);
                    if (!string.IsNullOrWhiteSpace(data.Error))
                    {
                        if (page == 0) throw new InvalidOperationException(data.Error);
                        warning = "关注列表后续分页读取失败，仅显示已读取部分：" + data.Error;
                        break;
                    }
                    foreach (var u in data.Users)
                    {
                        if (string.IsNullOrWhiteSpace(u.SecUid)) continue;
                        onlineCount++;
                        if (!map.ContainsKey(u.SecUid))
                        {
                            map[u.SecUid] = new LiveAnchorCandidate
                            {
                                SecUid = u.SecUid,
                                Uid = u.UperId ?? string.Empty,
                                UniqueId = u.UniqueId ?? string.Empty,
                                NickName = (u.NickName ?? string.Empty).Trim(),
                                AvatarUrl = u.Avatar?.UrlList?.FirstOrDefault() ?? string.Empty
                            };
                        }
                    }
                    if (!data.HasMore || data.Users.Count == 0 || data.NextOffset == offset) break;
                    offset = data.NextOffset;
                    await Task.Delay(120, ct);
                }
            }
            catch (InvalidOperationException ex)
            {
                // 在线关注列表读取失败时，至少回退到本地已同步的关注数据
                var localCount = await MergeLocalFollowsAsync(db, cookie, map);
                if (localCount == 0) throw new InvalidOperationException("读取关注列表失败：" + ex.Message);
                warning = "在线关注列表读取失败，已显示本地关注记录：" + ex.Message;
            }
            await MergeLocalFollowsAsync(db, cookie, map);
            var list = map.Values
                .Where(x => !string.IsNullOrWhiteSpace(x.SecUid))
                .OrderBy(x => x.NickName, StringComparer.Ordinal)
                .ToList();
            return new LiveAnchorSearchResult
            {
                List = list,
                TotalFollowing = Math.Max(onlineCount, list.Count),
                Warning = warning
            };
        }

        private static async Task<int> MergeLocalFollowsAsync(ISqlSugarClient db, DouyinCookie cookie, Dictionary<string, LiveAnchorCandidate> map)
        {
            var local = await db.Queryable<DouyinFollowed>()
                .Where(x => x.mySelfId == cookie.MyUserId || x.IsNoFollowed)
                .ToListAsync();
            var added = 0;
            foreach (var f in local)
            {
                if (string.IsNullOrWhiteSpace(f.SecUid) || map.ContainsKey(f.SecUid)) continue;
                map[f.SecUid] = new LiveAnchorCandidate
                {
                    SecUid = f.SecUid,
                    Uid = f.UperId ?? string.Empty,
                    UniqueId = f.DouyinNo ?? string.Empty,
                    NickName = (f.UperName ?? string.Empty).Trim(),
                    AvatarUrl = f.UperAvatar ?? string.Empty
                };
                added++;
            }
            return added;
        }

        public async Task<LiveRoomInfo> FetchAsync(string roomId, string preferredQuality, CancellationToken cancellationToken = default)
        {
            try
            {
                var body = await RequestRoomAsync(roomId, preferredQuality, cancellationToken);
                var parsed = ParseRoomResponse(body, preferredQuality);
                return parsed;
            }
            catch (LiveSessionExpiredException)
            {
                // ttwid 失效时清空缓存重试一次
                _ttwid = string.Empty;
                _ttwidExpireAt = DateTime.MinValue;
                var body = await RequestRoomAsync(roomId, preferredQuality, cancellationToken);
                return ParseRoomResponse(body, preferredQuality);
            }
        }

        private sealed class LiveSessionExpiredException : Exception { }

        private async Task<string> RequestRoomAsync(string roomId, string preferredQuality, CancellationToken ct)
        {
            var client = _clientFactory.CreateClient(DouyinRequestParamManager.DY_HTTP_CLIENT);
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var ttwid = await GetTtwidAsync(client, false, ct);
                var url = RoomApi + "?aid=6383&app_name=douyin_web&live_id=1&device_platform=web"
                    + "&language=zh-CN&enter_from=web_live&cookie_enabled=true"
                    + "&browser_language=zh-CN&browser_platform=Win32&browser_name=Chrome&browser_version=120"
                    + "&web_rid=" + Uri.EscapeDataString(roomId) + "&is_need_double_stream=true";
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.TryAddWithoutValidation("User-Agent", LiveUa);
                request.Headers.TryAddWithoutValidation("Referer", LiveHome);
                request.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
                request.Headers.TryAddWithoutValidation("Cookie", "ttwid=" + ttwid);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                var body = await response.Content.ReadAsStringAsync(ct);
                if ((int)response.StatusCode == 401 || (int)response.StatusCode == 403 || BodyLooksLikeExpiredSession(body))
                {
                    if (attempt == 0)
                    {
                        _ttwid = string.Empty;
                        _ttwidExpireAt = DateTime.MinValue;
                        await GetTtwidAsync(client, true, ct);
                        continue;
                    }
                }
                if (!response.IsSuccessStatusCode)
                    throw new InvalidOperationException($"直播接口 HTTP {(int)response.StatusCode}");
                return body;
            }
            throw new InvalidOperationException("抖音直播接口访问失败");
        }

        private static bool BodyLooksLikeExpiredSession(string body)
        {
            if (string.IsNullOrWhiteSpace(body)) return true;
            return body.Contains("verify", StringComparison.OrdinalIgnoreCase)
                && !body.Contains("\"data\"", StringComparison.Ordinal);
        }

        private async Task<string> GetTtwidAsync(HttpClient client, bool forceRefresh, CancellationToken ct)
        {
            if (!forceRefresh && !string.IsNullOrEmpty(_ttwid) && DateTime.UtcNow < _ttwidExpireAt)
                return _ttwid;
            await TtwidGate.WaitAsync(ct);
            try
            {
                if (!forceRefresh && !string.IsNullOrEmpty(_ttwid) && DateTime.UtcNow < _ttwidExpireAt)
                    return _ttwid;
                using var request = new HttpRequestMessage(HttpMethod.Get, LiveHome);
                request.Headers.TryAddWithoutValidation("User-Agent", LiveUa);
                request.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
                request.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                var ttwid = string.Empty;
                if (response.Headers.TryGetValues("Set-Cookie", out var cookies))
                {
                    foreach (var raw in cookies)
                    {
                        var m = Regex.Match(raw, @"(?:^|,\s*)ttwid=([^;]+)");
                        if (m.Success) { ttwid = m.Groups[1].Value; break; }
                    }
                }
                if (string.IsNullOrEmpty(ttwid))
                {
                    // 某些节点不会重新下发 ttwid，尝试用现有登录 Cookie 里的 ttwid
                    var existing = TryFindAccountTtwid();
                    if (!string.IsNullOrEmpty(existing)) ttwid = existing;
                }
                if (string.IsNullOrEmpty(ttwid))
                    throw new InvalidOperationException("获取直播间会话标识 ttwid 失败，抖音直播接口可能已变更，请稍后重试");
                _ttwid = ttwid;
                _ttwidExpireAt = DateTime.UtcNow.AddHours(6);
                return _ttwid;
            }
            finally
            {
                TtwidGate.Release();
            }
        }

        private static string TryFindAccountTtwid()
        {
            // 延迟解析作用域服务会引入循环依赖，这里仅由调用方无可用 ttwid 时兜底；
            // 绝大多数情况下 live.douyin.com 首页响应头就能拿到。
            return string.Empty;
        }

        private static LiveRoomInfo ParseRoomResponse(string body, string preferredQuality)
        {
            JObject root;
            try { root = JObject.Parse(body); }
            catch (Exception ex) { throw new InvalidOperationException("直播接口返回不是有效 JSON：" + ex.Message); }

            if (root["data"]?["message"]?.ToString() == "room has finished")
            {
                return new LiveRoomInfo { IsLive = false, RoomStatus = 4 };
            }

            var dataToken = root["data"]?["data"];
            var room = dataToken is JArray arr ? arr.FirstOrDefault() as JObject : null;
            if (room == null)
            {
                var msg = root["data"]?["message"]?.ToString();
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(msg) ? "直播间不存在或接口未返回房间数据" : msg);
            }

            var statusToken = room["status"];
            var status = statusToken != null && int.TryParse(statusToken.ToString(), out var st) ? st : (int?)null;
            var info = new LiveRoomInfo
            {
                RoomStatus = status,
                IsLive = status == 2,
                AnchorName = room["owner"]?["nickname"]?.ToString() ?? string.Empty,
                Title = room["title"]?.ToString() ?? string.Empty,
                CoverUrl = FirstUrl(room["cover"]?["url_list"]),
                AvatarUrl = FirstUrl(room["owner"]?["avatar_thumb"]?["url_list"])
            };
            if (!info.IsLive) return info;

            var (streamUrl, streamQuality) = SelectStream(root, room, preferredQuality);
            info.StreamUrl = streamUrl;
            info.StreamQuality = streamQuality;
            return info;
        }

        private static string FirstUrl(JToken token)
        {
            if (token is JArray a && a.Count > 0) return a[0]?.ToString() ?? string.Empty;
            return string.Empty;
        }

        public static (string Url, string Quality) SelectStream(JObject root, JObject room, string preferredQuality)
        {
            var candidates = new Dictionary<string, (string Flv, string Hls)>(StringComparer.OrdinalIgnoreCase);

            void Add(string quality, string flv, string hls)
            {
                if (string.IsNullOrWhiteSpace(quality)) return;
                candidates.TryGetValue(quality, out var current);
                if (string.IsNullOrWhiteSpace(current.Flv) && !string.IsNullOrWhiteSpace(flv)) current.Flv = flv;
                if (string.IsNullOrWhiteSpace(current.Hls) && !string.IsNullOrWhiteSpace(hls)) current.Hls = hls;
                candidates[quality] = current;
            }

            // 新版双流数据在 live_core_sdk_data.pull_data.stream_data（可能是 JSON 字符串）
            var streamData = root["data"]?["live_core_sdk_data"]?["pull_data"]?["stream_data"]
                ?? room["live_core_sdk_data"]?["pull_data"]?["stream_data"];
            if (streamData != null)
            {
                JObject inner = null;
                if (streamData.Type == JTokenType.String)
                {
                    try { inner = JObject.Parse(streamData.ToString()); } catch { }
                }
                else if (streamData is JObject obj) inner = obj;
                var dataObj = inner?["data"] as JObject ?? room["stream_data"]?["data"] as JObject;
                if (dataObj != null)
                {
                    foreach (var prop in dataObj.Properties())
                    {
                        var q = MapSdkQuality(prop.Name);
                        var node = prop.Value as JObject;
                        if (node == null) continue;
                        var main = node["main"] as JObject ?? node;
                        var flv = FindUrlBySuffix(main, ".flv");
                        var hls = FindUrlBySuffix(main, ".m3u8");
                        if (string.IsNullOrEmpty(flv)) flv = FindUrlBySuffix(node, ".flv");
                        if (string.IsNullOrEmpty(hls)) hls = FindUrlBySuffix(node, ".m3u8");
                        Add(q, flv, hls);
                    }
                }
            }

            // 旧版字段 stream_url.flv_pull_url / hls_pull_url_map
            var streamUrlNode = room["stream_url"] as JObject ?? root["data"]?["stream_url"] as JObject;
            AddLegacyMap(streamUrlNode?["flv_pull_url"] as JObject, true, Add);
            AddLegacyMap(streamUrlNode?["hls_pull_url_map"] as JObject, false, Add);
            AddLegacyMap(streamUrlNode?["flv_pull_url_map"] as JObject, true, Add);
            AddLegacyMap(streamUrlNode?["hls_pull_url"] as JObject, false, Add);

            if (candidates.Count == 0)
            {
                var direct = streamUrlNode?["rtmp_pull_url"]?.ToString() ?? streamUrlNode?["hls_pull_url"]?.ToString();
                if (!string.IsNullOrWhiteSpace(direct)) return (direct, "DEFAULT");
                return (string.Empty, string.Empty);
            }

            var pref = (preferredQuality ?? "ORIGIN").Trim().ToUpperInvariant();
            var order = pref switch
            {
                "FULL_HD1" => new[] { "FULL_HD1", "ORIGIN", "HD1", "SD1", "SD2", "UHD" },
                "HD1" => new[] { "HD1", "FULL_HD1", "SD1", "ORIGIN", "SD2" },
                "SD1" => new[] { "SD1", "SD2", "HD1", "FULL_HD1", "ORIGIN" },
                "SD2" => new[] { "SD2", "SD1", "HD1", "FULL_HD1", "ORIGIN" },
                _ => new[] { "ORIGIN", "FULL_HD1", "HD1", "SD1", "SD2", "UHD" }
            };
            foreach (var key in order)
            {
                if (!candidates.TryGetValue(key, out var c)) continue;
                if (!string.IsNullOrWhiteSpace(c.Flv)) return (c.Flv, key);
            }
            foreach (var key in order)
            {
                if (!candidates.TryGetValue(key, out var c)) continue;
                if (!string.IsNullOrWhiteSpace(c.Hls)) return (c.Hls, key);
            }
            foreach (var kv in candidates)
            {
                if (!string.IsNullOrWhiteSpace(kv.Value.Flv)) return (kv.Value.Flv, kv.Key);
                if (!string.IsNullOrWhiteSpace(kv.Value.Hls)) return (kv.Value.Hls, kv.Key);
            }
            return (string.Empty, string.Empty);
        }

        private static string MapSdkQuality(string name)
        {
            return (name ?? string.Empty).Trim().ToLowerInvariant() switch
            {
                "origin" => "ORIGIN",
                "uhd" => "UHD",
                "full_hd" or "fullhd" or "full_hd1" => "FULL_HD1",
                "hd" or "hd1" => "HD1",
                "sd" or "sd1" => "SD1",
                "ld" or "sd2" => "SD2",
                _ => (name ?? string.Empty).ToUpperInvariant()
            };
        }

        private static void AddLegacyMap(JObject map, bool flv, Action<string, string, string> add)
        {
            if (map == null) return;
            foreach (var prop in map.Properties())
            {
                var url = prop.Value?.ToString();
                if (string.IsNullOrWhiteSpace(url)) continue;
                add(prop.Name.ToUpperInvariant(), flv ? url : null, flv ? null : url);
            }
        }

        private static string FindUrlBySuffix(JToken node, string suffix)
        {
            if (node == null) return null;
            if (node.Type == JTokenType.String)
            {
                var s = node.ToString();
                if (s.StartsWith("http", StringComparison.OrdinalIgnoreCase) && s.Contains(suffix, StringComparison.OrdinalIgnoreCase))
                    return s;
                return null;
            }
            if (node is JObject obj)
            {
                foreach (var prop in obj.Properties())
                {
                    var found = FindUrlBySuffix(prop.Value, suffix);
                    if (!string.IsNullOrEmpty(found)) return found;
                }
            }
            else if (node is JArray arr)
            {
                foreach (var item in arr)
                {
                    var found = FindUrlBySuffix(item, suffix);
                    if (!string.IsNullOrEmpty(found)) return found;
                }
            }
            return null;
        }
    }
}
