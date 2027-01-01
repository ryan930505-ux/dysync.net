using dy.net.model.dto;
using dy.net.model.entity;
using dy.net.service;
using dy.net.utils;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SqlSugar;

namespace dy.net.Controllers
{
    [Authorize]
    [ApiController]
    [Route("api/live")]
    public class LiveController : ControllerBase
    {
        private readonly ISqlSugarClient _db;
        private readonly DouyinLiveService _liveService;
        private readonly DouyinLiveRecordingWorker _worker;

        public LiveController(ISqlSugarClient db, DouyinLiveService liveService, DouyinLiveRecordingWorker worker)
        {
            _db = db;
            _liveService = liveService;
            _worker = worker;
        }

        public class AddRoomRequest { public string Url { get; set; } public string Name { get; set; } }
        public class RoomIdRequest { public string Id { get; set; } }
        public class UpdateRoomRequest { public string Id { get; set; } public bool? AutoRecord { get; set; } public bool? Enabled { get; set; } }
        public class RecordingRequest { public string Id { get; set; } }
        public class LiveSettingsRequest { public string SavePath { get; set; } public string Quality { get; set; } public string Format { get; set; } public int? PollIntervalSeconds { get; set; } }

        [HttpGet("rooms")]
        public async Task<IActionResult> Rooms()
        {
            var rooms = await _db.Queryable<DouyinLiveRoom>().OrderBy(x => x.CreatedAt).ToListAsync();
            var result = rooms.Select(r =>
            {
                var isRecording = _worker.IsRecording(r.Id);
                return new
                {
                    r.Id, r.RoomId, r.SourceUrl, r.AnchorName, r.Title, r.CoverUrl, r.AvatarUrl,
                    r.SecUid, r.Uid, r.UniqueId,
                    r.Enabled, r.AutoRecord, Status = isRecording ? "recording" : r.Status,
                    r.LastCheckAt, r.LastLiveAt, r.LastRecordAt, r.LastError, r.CreatedAt, IsRecording = isRecording
                };
            }).ToList();
            return ApiResult.Success(result);
        }

        /// <summary>查找当前账号关注的博主，用于直接添加开播录屏监控。</summary>
        [HttpGet("anchor-candidates")]
        public async Task<IActionResult> AnchorCandidates(string cookieId, string keyword = null, bool refresh = false)
        {
            try { return ApiResult.Success(await _liveService.SearchAnchorsAsync(cookieId, keyword, refresh, HttpContext.RequestAborted)); }
            catch (ArgumentException ex) { return ApiResult.Fail(ex.Message); }
            catch (Exception ex) { return ApiResult.Fail("查找博主失败：" + ex.Message); }
        }

        [HttpPost("rooms/add")]
        public async Task<IActionResult> AddRoom(AddRoomRequest request)
        {
            var input = (request?.Url ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(input)) return ApiResult.Fail("请粘贴直播间链接、房间号，或博主主页链接");
            var config = await _db.Queryable<AppConfig>().FirstAsync();
            var quality = string.IsNullOrWhiteSpace(config?.LiveQuality) ? "ORIGIN" : config.LiveQuality;

            var expandedInput = input;
            string roomId = null;
            try { roomId = DouyinLiveService.ExtractRoomId(expandedInput); } catch (ArgumentException) { }

            if (string.IsNullOrWhiteSpace(roomId))
            {
                try { expandedInput = await _liveService.ResolveShareInputAsync(expandedInput, HttpContext.RequestAborted); }
                catch { }
                try { roomId = DouyinLiveService.ExtractRoomId(expandedInput); } catch (ArgumentException) { }
            }

            if (!string.IsNullOrWhiteSpace(roomId))
            {
                if (await _db.Queryable<DouyinLiveRoom>().Where(x => x.RoomId == roomId && (x.SecUid == null || x.SecUid == "")).AnyAsync())
                    return ApiResult.Fail("这个直播间已经在列表里了");
                LiveRoomInfo info;
                try { info = await _liveService.FetchAsync(roomId, quality, HttpContext.RequestAborted); }
                catch (Exception ex) { return ApiResult.Fail("读取直播间信息失败：" + ex.Message); }
                var room = new DouyinLiveRoom
                {
                    Id = Guid.NewGuid().ToString("N"),
                    RoomId = roomId,
                    SourceUrl = "https://live.douyin.com/" + roomId,
                    AnchorName = string.IsNullOrWhiteSpace(info.AnchorName) ? (string.IsNullOrWhiteSpace(request.Name) ? roomId : request.Name.Trim()) : info.AnchorName,
                    Title = info.Title,
                    CoverUrl = info.CoverUrl,
                    AvatarUrl = info.AvatarUrl,
                    Enabled = true,
                    AutoRecord = true,
                    Status = info.IsLive ? "live" : "idle",
                    LastCheckAt = DateTime.Now,
                    LastLiveAt = info.IsLive ? DateTime.Now : null,
                    CreatedAt = DateTime.Now
                };
                await _db.Insertable(room).ExecuteCommandAsync();
                return ApiResult.Success(room);
            }

            // 非直播间链接：按博主主页链接/分享口令解析 sec_uid，不要求关注该博主
            var secUid = DouyinLiveService.ExtractSecUid(expandedInput);
            if (string.IsNullOrWhiteSpace(secUid))
                return ApiResult.Fail("无法解析：请粘贴直播间链接、房间号，或博主主页链接（douyin.com/user/...）");
            if (await _db.Queryable<DouyinLiveRoom>().Where(x => x.SecUid == secUid).AnyAsync())
                return ApiResult.Fail("这个博主已经在监控列表里了");
            LiveRoomInfo anchorInfo;
            try { anchorInfo = await _liveService.FetchAnchorLiveAsync(secUid, quality, HttpContext.RequestAborted); }
            catch (Exception ex) { return ApiResult.Fail("读取博主主页失败：" + ex.Message); }
            var profileRoom = new DouyinLiveRoom
            {
                Id = Guid.NewGuid().ToString("N"),
                RoomId = !string.IsNullOrWhiteSpace(anchorInfo.UniqueId) ? anchorInfo.UniqueId
                    : (!string.IsNullOrWhiteSpace(anchorInfo.Uid) ? anchorInfo.Uid : "sec-" + secUid[^8..]),
                SecUid = secUid,
                Uid = anchorInfo.Uid,
                UniqueId = anchorInfo.UniqueId,
                SourceUrl = "https://www.douyin.com/user/" + secUid,
                AnchorName = string.IsNullOrWhiteSpace(anchorInfo.AnchorName) ? (string.IsNullOrWhiteSpace(request.Name) ? "博主" : request.Name.Trim()) : anchorInfo.AnchorName,
                Title = anchorInfo.Title,
                CoverUrl = anchorInfo.CoverUrl,
                AvatarUrl = anchorInfo.AvatarUrl,
                Enabled = true,
                AutoRecord = true,
                Status = anchorInfo.IsLive ? "live" : "idle",
                // 正在直播的新博主留空检查时间，让后台轮询在几秒内立即开录
                LastCheckAt = anchorInfo.IsLive ? null : DateTime.Now,
                LastLiveAt = anchorInfo.IsLive ? DateTime.Now : null,
                CreatedAt = DateTime.Now
            };
            await _db.Insertable(profileRoom).ExecuteCommandAsync();
            return ApiResult.Success(profileRoom);
        }

        [HttpPost("rooms/update")]
        public async Task<IActionResult> UpdateRoom(UpdateRoomRequest request)
        {
            var room = await _db.Queryable<DouyinLiveRoom>().InSingleAsync(request?.Id);
            if (room == null) return ApiResult.Fail("直播间不存在");
            var autoOff = request.AutoRecord.HasValue && !request.AutoRecord.Value;
            var disabled = request.Enabled.HasValue && !request.Enabled.Value;
            if (request.AutoRecord.HasValue) room.AutoRecord = request.AutoRecord.Value;
            if (request.Enabled.HasValue) room.Enabled = request.Enabled.Value;
            if (request.AutoRecord.HasValue && request.AutoRecord.Value)
                _worker.AllowAutoRestart(room.Id);
            if ((autoOff || disabled) && _worker.IsRecording(room.Id))
                await _worker.StopAsync(room.Id);
            await _db.Updateable(room).ExecuteCommandAsync();
            return ApiResult.Success(room);
        }

        [HttpPost("rooms/delete")]
        public async Task<IActionResult> DeleteRoom(RoomIdRequest request)
        {
            var room = await _db.Queryable<DouyinLiveRoom>().InSingleAsync(request?.Id);
            if (room == null) return ApiResult.Fail("直播间不存在");

            if (_worker.IsRecording(room.Id))
            {
                await _worker.StopAsync(room.Id, suppressAutoRestart: true);
                if (_worker.IsRecording(room.Id))
                    return ApiResult.Fail("录制正在收尾，请稍后再删除");
            }

            var recordings = await _db.Queryable<DouyinLiveRecording>()
                .Where(x => x.RoomDbId == room.Id || x.RoomId == room.RoomId)
                .ToListAsync();

            foreach (var recording in recordings)
            {
                if (recording.Status == "recording")
                    return ApiResult.Fail("该博主还有录制中的任务，请先停止录制");

                var deleteError = DeleteRecordingFiles(recording);
                if (deleteError != null)
                    return ApiResult.Fail($"录制文件删除失败，已保留监控记录：{deleteError}");
            }

            var transactionOk = true;
            await _db.Ado.UseTranAsync(async () =>
            {
                await _db.Deleteable<DouyinLiveRecording>()
                    .Where(x => x.RoomDbId == room.Id || x.RoomId == room.RoomId)
                    .ExecuteCommandAsync();
                await _db.Deleteable<DouyinLiveRoom>().In(room.Id).ExecuteCommandAsync();
            }, ex =>
            {
                transactionOk = false;
                Serilog.Log.Error(ex, "删除直播博主及录制记录失败：RoomId={RoomId}", room.Id);
            });

            if (!transactionOk)
                return ApiResult.Fail("数据库删除失败，磁盘文件已尝试清理，请重试");

            return ApiResult.Success<object>(null, $"已删除博主监控及 {recordings.Count} 条录屏/录音文件");
        }

        [HttpPost("rooms/check")]
        public async Task<IActionResult> CheckRoom(RoomIdRequest request)
        {
            try
            {
                var (room, info) = await _worker.CheckNowAsync(request?.Id, HttpContext.RequestAborted);
                return ApiResult.Success(new
                {
                    room = new
                    {
                        room.Id, room.RoomId, room.SourceUrl, room.AnchorName, room.Title, room.CoverUrl, room.AvatarUrl,
                        room.SecUid, room.Uid, room.UniqueId,
                        room.Enabled, room.AutoRecord, Status = _worker.IsRecording(room.Id) ? "recording" : room.Status,
                        room.LastCheckAt, room.LastLiveAt, room.LastRecordAt, room.LastError, room.CreatedAt,
                        IsRecording = _worker.IsRecording(room.Id)
                    },
                    isLive = info.IsLive
                });
            }
            catch (Exception ex) { return ApiResult.Fail(ex.Message); }
        }

        [HttpPost("rooms/start")]
        public async Task<IActionResult> StartRoom(RoomIdRequest request)
        {
            try { return ApiResult.Success(await _worker.StartNowAsync(request?.Id, HttpContext.RequestAborted)); }
            catch (Exception ex) { return ApiResult.Fail(ex.Message); }
        }

        [HttpPost("rooms/stop")]
        public async Task<IActionResult> StopRoom(RoomIdRequest request)
        {
            var stopped = await _worker.StopAsync(request?.Id, suppressAutoRestart: true);
            return stopped ? ApiResult.Success() : ApiResult.Fail("该直播间当前没有在录制");
        }

        [HttpGet("recordings")]
        public async Task<IActionResult> Recordings(int page = 1, int pageSize = 20, string roomId = null)
        {
            page = Math.Max(1, page);
            pageSize = Math.Clamp(pageSize, 1, 100);
            RefAsync<int> total = 0;
            var query = _db.Queryable<DouyinLiveRecording>();
            if (!string.IsNullOrWhiteSpace(roomId)) query = query.Where(x => x.RoomDbId == roomId || x.RoomId == roomId);
            var records = await query.OrderByDescending(x => x.StartedAt).OrderByDescending(x => x.Id)
                .ToPageListAsync(page, pageSize, total);
            foreach (var rec in records.Where(x => x.Status == "recording" && !string.IsNullOrWhiteSpace(x.FilePath)))
            {
                try
                {
                    var info = new System.IO.FileInfo(rec.FilePath);
                    if (info.Exists) rec.FileSize = info.Length;
                }
                catch { }
            }
            return ApiResult.Success(new { records, total = total.Value });
        }

        [HttpPost("recordings/convert")]
        public async Task<IActionResult> ConvertRecording(RecordingRequest request)
        {
            try { return ApiResult.Success(await _worker.ConvertToMp4Async(request?.Id, HttpContext.RequestAborted)); }
            catch (Exception ex) { return ApiResult.Fail(ex.Message); }
        }

        [HttpPost("recordings/delete")]
        public async Task<IActionResult> DeleteRecording(RecordingRequest request)
        {
            var record = await _db.Queryable<DouyinLiveRecording>().InSingleAsync(request?.Id);
            if (record == null) return ApiResult.Fail("录制记录不存在");
            if (record.Status == "recording" || _worker.IsRecording(record.RoomDbId))
                return ApiResult.Fail("录制尚未结束，请先停止录制再删除");

            var deleteError = DeleteRecordingFiles(record);
            if (deleteError != null)
                return ApiResult.Fail("删除原文件失败，已保留录制记录：" + deleteError);

            await _db.Deleteable<DouyinLiveRecording>().In(record.Id).ExecuteCommandAsync();
            return ApiResult.Success<object>(null, "录制记录和原文件已删除");
        }

        private static string DeleteRecordingFiles(DouyinLiveRecording record)
        {
            var pathsToDelete = BuildRecordingFilePaths(record);
            foreach (var path in pathsToDelete)
            {
                try
                {
                    if (!System.IO.File.Exists(path)) continue;
                    var safe = UserPathGuard.ValidateFile(path, "直播录屏文件");
                    System.IO.File.Delete(safe);
                    EmptyDirectoryCleaner.PruneEmptyParents(safe);
                }
                catch (Exception ex)
                {
                    return $"{System.IO.Path.GetFileName(path)}：{ex.Message}";
                }
            }
            return null;
        }

        private static List<string> BuildRecordingFilePaths(DouyinLiveRecording record)
        {
            var paths = new List<string>();
            void AddPath(string path)
            {
                if (string.IsNullOrWhiteSpace(path)) return;
                var normalized = path.Trim();
                if (!paths.Contains(normalized, StringComparer.OrdinalIgnoreCase))
                    paths.Add(normalized);
            }

            AddPath(record.FilePath);
            AddPath(record.Mp4Path);

            // 有些版本会把直播音轨单独导出为 m4a/mp3；与录屏主文件同名的伴生音频一并清理。
            foreach (var primary in new[] { record.FilePath, record.Mp4Path })
            {
                if (string.IsNullOrWhiteSpace(primary)) continue;
                var directory = System.IO.Path.GetDirectoryName(primary.Trim());
                var stem = System.IO.Path.GetFileNameWithoutExtension(primary.Trim());
                if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(stem)) continue;

                foreach (var extension in new[] { ".m4a", ".mp3", ".wav", ".aac", ".flac", ".ogg" })
                    AddPath(System.IO.Path.Combine(directory, stem + extension));
            }

            return paths;
        }

        [HttpGet("recordings/{id}/download")]
        public async Task<IActionResult> DownloadRecording(string id, bool mp4 = false)
        {
            var record = await _db.Queryable<DouyinLiveRecording>().InSingleAsync(id);
            if (record == null) return NotFound("录制记录不存在");
            if (record.Status == "recording") return ApiResult.Fail("录制中的文件暂不可下载，请先停止录制");
            var path = mp4 ? record.Mp4Path : record.FilePath;
            if (string.IsNullOrWhiteSpace(path) && mp4) path = record.FilePath;
            if (string.IsNullOrWhiteSpace(path)) return NotFound("录制文件不存在");
            try { path = UserPathGuard.ValidateFile(path, "直播录屏文件"); }
            catch (UserPathException) { return NotFound("录制文件不存在或路径不可访问"); }
            if (!System.IO.File.Exists(path)) return NotFound("录制文件不存在");
            var isMp4 = path.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase);
            return PhysicalFile(path, isMp4 ? "video/mp4" : "video/x-flv", Path.GetFileName(path), enableRangeProcessing: true);
        }

        [HttpGet("settings")]
        public async Task<IActionResult> GetSettings()
        {
            var config = await _db.Queryable<AppConfig>().FirstAsync();
            var configuredPath = config?.LiveRecordPath?.Trim();
            string effectivePath;
            if (string.IsNullOrWhiteSpace(configuredPath))
            {
                effectivePath = _worker.DefaultDirectory;
            }
            else
            {
                try { effectivePath = _worker.ResolveSaveDirectory(configuredPath); }
                catch { effectivePath = _worker.DefaultDirectory; }
            }

            return ApiResult.Success(new
            {
                // savePath 保留为当前全局配置值；configuredSavePath 供设置页回填，避免把默认目录误写成显式配置。
                savePath = configuredPath ?? string.Empty,
                configuredSavePath = configuredPath ?? string.Empty,
                effectiveSavePath = effectivePath,
                defaultSavePath = _worker.DefaultDirectory,
                quality = string.IsNullOrWhiteSpace(config?.LiveQuality) ? "ORIGIN" : config.LiveQuality,
                format = DouyinLiveRecordingWorker.NormalizeFormat(config?.LiveFormat),
                pollIntervalSeconds = Math.Clamp(config?.LivePollIntervalSeconds ?? 60, 15, 600)
            });
        }

        [HttpPost("settings")]
        public async Task<IActionResult> SaveSettings(LiveSettingsRequest request)
        {
            var config = await _db.Queryable<AppConfig>().FirstAsync();
            if (config == null) return ApiResult.Fail("系统配置尚未初始化");
            var quality = (request?.Quality ?? "ORIGIN").Trim().ToUpperInvariant();
            if (quality != "ORIGIN" && quality != "FULL_HD1" && quality != "HD1" && quality != "SD1" && quality != "SD2")
                return ApiResult.Fail("不支持的画质档位");
            var poll = Math.Clamp(request?.PollIntervalSeconds ?? 60, 15, 600);
            var format = DouyinLiveRecordingWorker.NormalizeFormat(request?.Format);
            string savePath = request?.SavePath?.Trim();
            if (!string.IsNullOrWhiteSpace(savePath))
            {
                try
                {
                    savePath = DouyinPathLayout.EnsureSuffix(savePath, DouyinPathLayout.LiveSuffix);
                    savePath = _worker.ResolveSaveDirectory(savePath);
                }
                catch (Exception ex) { return ApiResult.Fail(ex.Message); }
            }
            config.LiveRecordPath = string.IsNullOrWhiteSpace(savePath) ? null : savePath;
            config.LiveQuality = quality;
            config.LiveFormat = format;
            config.LivePollIntervalSeconds = poll;
            await _db.Updateable(config)
                .UpdateColumns(x => new { x.LiveRecordPath, x.LiveQuality, x.LiveFormat, x.LivePollIntervalSeconds })
                .ExecuteCommandAsync();
            // 全局设置只作为默认值；账号里单独配置的录屏路径继续优先，不能在自动保存时被批量清空。
            return ApiResult.Success(new
            {
                savePath = config.LiveRecordPath ?? string.Empty,
                configuredSavePath = config.LiveRecordPath ?? string.Empty,
                effectiveSavePath = string.IsNullOrWhiteSpace(config.LiveRecordPath) ? _worker.DefaultDirectory : config.LiveRecordPath,
                defaultSavePath = _worker.DefaultDirectory,
                quality, format, pollIntervalSeconds = poll
            });
        }
    }
}
