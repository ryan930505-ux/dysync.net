using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using dy.net.extension;
using dy.net.model.entity;
using dy.net.utils;
using Serilog;
using SqlSugar;

namespace dy.net.service
{
    /// <summary>
    /// 直播监控与 FFmpeg 录制。后台按房间配置轮询开播状态，自动起录；同一时间每个房间只保留一个录制进程。
    /// </summary>
    public class DouyinLiveRecordingWorker : BackgroundService
    {
        private const string LiveUa = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";
        private sealed class ActiveRecording
        {
            public Process Process { get; set; }
            public DouyinLiveRecording Record { get; set; }
            public string RoomDbId { get; set; }
            public volatile bool StopRequested;
        }

        private readonly IServiceScopeFactory _scopes;
        private readonly IConfiguration _configuration;
        private readonly DouyinLiveService _liveService;
        private readonly ConcurrentDictionary<string, ActiveRecording> _active = new();
        private readonly ConcurrentDictionary<string, string> _manualStopped = new();
        private readonly ConcurrentDictionary<string, string> _failedPause = new();
        private readonly SemaphoreSlim _startGate = new(1, 1);

        public string DefaultDirectory { get; }
        public bool IsFpk => string.Equals(_configuration["deploy"], "fn", StringComparison.OrdinalIgnoreCase);
        public bool IsAnyRecording => !_active.IsEmpty;

        public DouyinLiveRecordingWorker(IServiceScopeFactory scopes, IConfiguration configuration, DouyinLiveService liveService)
        {
            _scopes = scopes;
            _configuration = configuration;
            _liveService = liveService;
            var fpkDataRoot = string.IsNullOrWhiteSpace(ServiceExtension.FnDataFolder)
                ? AppContext.BaseDirectory : Path.GetDirectoryName(Path.GetFullPath(ServiceExtension.FnDataFolder));
            DefaultDirectory = IsFpk ? Path.Combine(fpkDataRoot!, "live-recordings") : OperatingSystem.IsWindows()
                ? Path.Combine(AppContext.BaseDirectory, "live-recordings") : "/app/live-recordings";
        }

        public string ResolveSaveDirectory(string configuredDirectory)
        {
            var directory = !string.IsNullOrWhiteSpace(configuredDirectory) ? configuredDirectory.Trim() : DefaultDirectory;
            try
            {
                return UserPathGuard.ValidateDirectory(directory, "直播录屏路径", mustExist: false);
            }
            catch (UserPathException ex)
            {
                throw new InvalidOperationException(ex.Message);
            }
        }

        public static string NormalizeFormat(string format)
            => string.Equals((format ?? string.Empty).Trim(), "flv", StringComparison.OrdinalIgnoreCase) ? "flv" : "mp4";

        /// <summary>优先使用抖音授权里当前账号的录屏路径，其次使用直播录屏页设置的路径；自动补 /录屏 后缀。</summary>
        public async Task<string> ResolveConfiguredRootAsync(ISqlSugarClient db, AppConfig config)
        {
            var cookie = await db.Queryable<DouyinCookie>()
                .Where(x => x.LiveSavePath != null && x.LiveSavePath != "")
                .OrderByDescending(x => x.Status).OrderBy(x => x.Id).FirstAsync();
            var configured = !string.IsNullOrWhiteSpace(cookie?.LiveSavePath) ? cookie.LiveSavePath : config?.LiveRecordPath;
            configured = DouyinPathLayout.EnsureSuffix(configured, DouyinPathLayout.LiveSuffix);
            return ResolveSaveDirectory(configured);
        }

        private static string VersionedError(string message)
            => AppVersion.PrefixError(string.IsNullOrWhiteSpace(message) ? "未知错误" : message);

        private string FfmpegExecutable()
        {
            var path = _configuration["LiveRecording:FfmpegPath"];
            if (!string.IsNullOrWhiteSpace(path)) return path;
            path = _configuration["AudioExport:FfmpegPath"];
            if (!string.IsNullOrWhiteSpace(path)) return path;
            return IsFpk ? "/usr/bin/ffmpeg" : OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            // 进程重启后，上次未收尾的录制记录统一标记为中断。
            try
            {
                using var scope = _scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ISqlSugarClient>();
                var interruptedError = AppVersion.PrefixError("服务重启，录制中断");
                await db.Updateable<DouyinLiveRecording>()
                    .SetColumns(x => new DouyinLiveRecording { Status = "failed", EndedAt = DateTime.Now, Error = interruptedError })
                    .Where(x => x.Status == "recording").ExecuteCommandAsync();
                await db.Updateable<DouyinLiveRoom>()
                    .SetColumns(x => new DouyinLiveRoom { Status = "idle" })
                    .Where(x => x.Status == "recording").ExecuteCommandAsync();
            }
            catch (Exception ex) { Log.Warning(ex, "初始化直播录制状态失败"); }

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await PollRoomsAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    Log.Error(ex, "直播开播轮询失败");
                }
                try { await Task.Delay(5000, stoppingToken); }
                catch (OperationCanceledException) { break; }
            }

            // 退出服务时停止全部录制，让 ffmpeg 写文件尾。
            foreach (var roomId in _active.Keys.ToList())
            {
                try { await StopAsync(roomId); } catch { }
            }
        }

        private async Task PollRoomsAsync(CancellationToken stoppingToken)
        {
            int interval;
            string quality;
            List<DouyinLiveRoom> rooms;
            using (var scope = _scopes.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<ISqlSugarClient>();
                var config = await db.Queryable<AppConfig>().FirstAsync();
                interval = Math.Clamp(config?.LivePollIntervalSeconds ?? 60, 15, 600);
                quality = string.IsNullOrWhiteSpace(config?.LiveQuality) ? "ORIGIN" : config.LiveQuality;
                rooms = await db.Queryable<DouyinLiveRoom>().Where(x => x.Enabled).OrderBy(x => x.CreatedAt).ToListAsync();
            }

            foreach (var room in rooms)
            {
                stoppingToken.ThrowIfCancellationRequested();
                if (_active.ContainsKey(room.Id)) continue;
                if (room.LastCheckAt.HasValue && (DateTime.Now - room.LastCheckAt.Value).TotalSeconds < interval) continue;

                try
                {
                    var info = await FetchRoomInfoAsync(room, quality, stoppingToken);
                    using var scope = _scopes.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<ISqlSugarClient>();
                    var fresh = await db.Queryable<DouyinLiveRoom>().InSingleAsync(room.Id);
                    if (fresh == null || !fresh.Enabled) continue;

                    fresh.LastCheckAt = DateTime.Now;
                    if (!string.IsNullOrWhiteSpace(info.AnchorName)) fresh.AnchorName = info.AnchorName;
                    if (!string.IsNullOrWhiteSpace(info.Title)) fresh.Title = info.Title;
                    if (!string.IsNullOrWhiteSpace(info.CoverUrl)) fresh.CoverUrl = info.CoverUrl;
                    if (!string.IsNullOrWhiteSpace(info.AvatarUrl)) fresh.AvatarUrl = info.AvatarUrl;
                    var today = DateTime.Now.ToString("yyyy-MM-dd");
                    var failedPaused = _failedPause.TryGetValue(fresh.Id, out var failedDate) && failedDate == today;
                    if (!failedPaused) fresh.LastError = null;
                    if (info.IsLive)
                    {
                        fresh.LastLiveAt = DateTime.Now;
                        var manuallyStopped = _manualStopped.TryGetValue(fresh.Id, out var stoppedDate) && stoppedDate == today;
                        if (failedPaused)
                        {
                            // 录制失败后当天暂停自动重试，保留失败原因，避免每轮轮询反复产生空文件
                            if (string.IsNullOrWhiteSpace(fresh.LastError)) fresh.LastError = VersionedError("录制失败后今日已暂停自动重试，可手动重新开始录制");
                            fresh.Status = "error";
                        }
                        else if (fresh.AutoRecord && !manuallyStopped && !string.IsNullOrWhiteSpace(info.StreamUrl))
                        {
                            var appConfig = await db.Queryable<AppConfig>().FirstAsync();
                            await TryStartInternalAsync(db, fresh, info, appConfig);
                            if (!_active.ContainsKey(fresh.Id)) fresh.Status = "live";
                        }
                        else
                        {
                            fresh.Status = "live";
                        }
                    }
                    else
                    {
                        _manualStopped.TryRemove(fresh.Id, out _);
                        _failedPause.TryRemove(fresh.Id, out _);
                        fresh.LastError = null;
                        fresh.Status = "idle";
                    }
                    await db.Updateable(fresh).ExecuteCommandAsync();
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    Log.Warning(ex, "检查直播间 {RoomId} 失败", room.RoomId);
                    try
                    {
                        using var scope = _scopes.CreateScope();
                        var db = scope.ServiceProvider.GetRequiredService<ISqlSugarClient>();
                        var fresh = await db.Queryable<DouyinLiveRoom>().InSingleAsync(room.Id);
                        if (fresh != null)
                        {
                            fresh.LastCheckAt = DateTime.Now;
                            fresh.LastError = VersionedError(ShortError(ex.Message));
                            fresh.Status = _active.ContainsKey(fresh.Id) ? "recording" : "error";
                            await db.Updateable(fresh).ExecuteCommandAsync();
                        }
                    }
                    catch { }
                }
            }
        }

        private Task<LiveRoomInfo> FetchRoomInfoAsync(DouyinLiveRoom room, string quality, CancellationToken ct)
        {
            if (!string.IsNullOrWhiteSpace(room.SecUid))
                return _liveService.FetchAnchorLiveAsync(room.SecUid, quality, ct);
            return _liveService.FetchAsync(room.RoomId, quality, ct);
        }

        private static string ShortError(string message)
        {
            message ??= "未知错误";
            return message.Length > 500 ? message[..500] : message;
        }

        /// <summary>立即检查一次直播间状态，并按设置决定是否开播录制。</summary>
        public async Task<(DouyinLiveRoom Room, LiveRoomInfo Info)> CheckNowAsync(string roomDbId, CancellationToken ct = default)
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ISqlSugarClient>();
            var room = await db.Queryable<DouyinLiveRoom>().InSingleAsync(roomDbId);
            if (room == null) throw new InvalidOperationException("直播间不存在");
            var config = await db.Queryable<AppConfig>().FirstAsync();
            var quality = string.IsNullOrWhiteSpace(config?.LiveQuality) ? "ORIGIN" : config.LiveQuality;
            var info = await FetchRoomInfoAsync(room, quality, ct);
            room.LastCheckAt = DateTime.Now;
            if (!string.IsNullOrWhiteSpace(info.AnchorName)) room.AnchorName = info.AnchorName;
            if (!string.IsNullOrWhiteSpace(info.Title)) room.Title = info.Title;
            if (!string.IsNullOrWhiteSpace(info.CoverUrl)) room.CoverUrl = info.CoverUrl;
            if (!string.IsNullOrWhiteSpace(info.AvatarUrl)) room.AvatarUrl = info.AvatarUrl;
            room.LastError = null;
            if (info.IsLive)
            {
                room.LastLiveAt = DateTime.Now;
                _failedPause.TryRemove(room.Id, out _);
                if (room.AutoRecord && !string.IsNullOrWhiteSpace(info.StreamUrl))
                    await TryStartInternalAsync(db, room, info, config);
                if (!_active.ContainsKey(room.Id)) room.Status = "live";
            }
            else if (!_active.ContainsKey(room.Id))
            {
                room.Status = "idle";
            }
            await db.Updateable(room).ExecuteCommandAsync();
            return (room, info);
        }

        /// <summary>手动立即开始录制（不论是否自动录制）。</summary>
        public async Task<DouyinLiveRecording> StartNowAsync(string roomDbId, CancellationToken ct = default)
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ISqlSugarClient>();
            var room = await db.Queryable<DouyinLiveRoom>().InSingleAsync(roomDbId);
            if (room == null) throw new InvalidOperationException("直播间不存在");
            if (_active.ContainsKey(room.Id)) throw new InvalidOperationException("该直播间正在录制中");
            var config = await db.Queryable<AppConfig>().FirstAsync();
            var quality = string.IsNullOrWhiteSpace(config?.LiveQuality) ? "ORIGIN" : config.LiveQuality;
            var info = await FetchRoomInfoAsync(room, quality, ct);
            room.LastCheckAt = DateTime.Now;
            if (!string.IsNullOrWhiteSpace(info.AnchorName)) room.AnchorName = info.AnchorName;
            if (!string.IsNullOrWhiteSpace(info.Title)) room.Title = info.Title;
            if (!string.IsNullOrWhiteSpace(info.CoverUrl)) room.CoverUrl = info.CoverUrl;
            if (!string.IsNullOrWhiteSpace(info.AvatarUrl)) room.AvatarUrl = info.AvatarUrl;
            if (!info.IsLive || string.IsNullOrWhiteSpace(info.StreamUrl))
            {
                room.Status = "idle";
                await db.Updateable(room).ExecuteCommandAsync();
                throw new InvalidOperationException("当前未开播或未获取到可用直播流");
            }
            room.LastLiveAt = DateTime.Now;
            _manualStopped.TryRemove(room.Id, out _);
            _failedPause.TryRemove(room.Id, out _);
            await TryStartInternalAsync(db, room, info, config, true);
            await db.Updateable(room).ExecuteCommandAsync();
            if (!_active.TryGetValue(room.Id, out var active))
                throw new InvalidOperationException("录制进程启动失败");
            return active.Record;
        }

        private async Task TryStartInternalAsync(ISqlSugarClient db, DouyinLiveRoom room, LiveRoomInfo info, AppConfig config, bool manual = false)
        {
            await _startGate.WaitAsync();
            try
            {
                if (_active.ContainsKey(room.Id)) return;
                var safeRoot = await ResolveConfiguredRootAsync(db, config);
                var anchor = string.IsNullOrWhiteSpace(room.AnchorName) ? room.RoomId : room.AnchorName;
                var anchorFolder = Path.Combine(safeRoot, SanitizeFileName(anchor));
                Directory.CreateDirectory(anchorFolder);
                var startedAt = DateTime.Now;
                var format = NormalizeFormat(config?.LiveFormat);
                var fileName = $"{SanitizeFileName(anchor)}_{room.RoomId}_{startedAt:yyyyMMdd-HHmmss}.{format}";
                var outputPath = Path.Combine(anchorFolder, fileName);
                try { outputPath = UserPathGuard.ValidateFilePathForWrite(outputPath, "直播录屏路径"); }
                catch (UserPathException ex) { throw new InvalidOperationException(ex.Message); }

                var record = new DouyinLiveRecording
                {
                    Id = Guid.NewGuid().ToString("N"),
                    RoomDbId = room.Id,
                    RoomId = room.RoomId,
                    AnchorName = room.AnchorName,
                    Title = room.Title,
                    FilePath = outputPath,
                    Mp4Path = format == "mp4" ? outputPath : null,
                    Quality = string.IsNullOrWhiteSpace(info.StreamQuality) ? "ORIGIN" : info.StreamQuality,
                    Status = "recording",
                    StartedAt = startedAt
                };

                var executable = FfmpegExecutable();
                var psi = new ProcessStartInfo
                {
                    FileName = executable,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                var args = new List<string>
                {
                    "-hide_banner", "-loglevel", "warning", "-nostats", "-y",
                    "-rw_timeout", "20000000",
                    "-reconnect", "1", "-reconnect_streamed", "1", "-reconnect_on_network_error", "1",
                    "-reconnect_on_http_error", "500,502,503,504",
                    "-reconnect_delay_max", "10",
                    "-user_agent", LiveUa,
                    "-headers", "Referer: https://live.douyin.com/\r\n",
                    "-i", info.StreamUrl,
                    "-c", "copy"
                };
                if (format == "mp4")
                {
                    // 分片 MP4：录制中也能正常收尾，进程异常退出时已写入的部分仍可播放。
                    args.AddRange(new[] { "-movflags", "+frag_keyframe+empty_moov+default_base_moof", "-f", "mp4", outputPath });
                }
                else
                {
                    args.AddRange(new[] { "-f", "flv", outputPath });
                }
                foreach (var a in args) psi.ArgumentList.Add(a);

                Process process;
                try { process = Process.Start(psi); }
                catch (Exception ex) when (ex is Win32Exception || ex is InvalidOperationException)
                {
                    throw new InvalidOperationException("无法启动 FFmpeg，请检查 ffmpeg 是否安装：" + ex.Message);
                }
                if (process == null) throw new InvalidOperationException("FFmpeg 进程启动失败");

                var active = new ActiveRecording { Process = process, Record = record, RoomDbId = room.Id };
                _active[room.Id] = active;
                try
                {
                    await db.Insertable(record).ExecuteCommandAsync();
                    room.Status = "recording";
                    room.LastRecordAt = startedAt;
                    room.LastError = null;
                    await db.Updateable(room).ExecuteCommandAsync();
                }
                catch
                {
                    // 进程已启动但状态落库失败时，必须立刻回收，避免留下无人监控的 FFmpeg。
                    active.StopRequested = true;
                    try { if (!process.HasExited) process.Kill(true); } catch { }
                    try { process.Dispose(); } catch { }
                    _active.TryRemove(room.Id, out _);
                    try
                    {
                        await db.Updateable<DouyinLiveRecording>()
                            .SetColumns(x => new DouyinLiveRecording { Status = "failed", EndedAt = DateTime.Now, Error = VersionedError("录制状态写入数据库失败，已停止 FFmpeg") })
                            .Where(x => x.Id == record.Id)
                            .ExecuteCommandAsync();
                    }
                    catch { }
                    throw;
                }

                _ = MonitorAsync(active);
            }
            finally
            {
                _startGate.Release();
            }
        }

        private async Task MonitorAsync(ActiveRecording active)
        {
            var stderrTail = ReadErrorTailAsync(active.Process.StandardError);
            var stdoutDrain = DrainAsync(active.Process.StandardOutput);
            try { await active.Process.WaitForExitAsync(); } catch { }
            await Task.WhenAll(stderrTail, stdoutDrain);
            var errText = (await stderrTail).Trim();
            var exitCode = -1;
            try { exitCode = active.Process.ExitCode; } catch { }
            try { active.Process.Dispose(); } catch { }

            long fileSize = 0;
            try { if (File.Exists(active.Record.FilePath)) fileSize = new FileInfo(active.Record.FilePath).Length; } catch { }

            var status = active.StopRequested ? "stopped" : (fileSize > 0 ? "completed" : "failed");
            var error = status == "failed"
                ? (string.IsNullOrWhiteSpace(errText) ? $"FFmpeg 退出码 {exitCode}" : errText)
                : null;
            try
            {
                using var scope = _scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ISqlSugarClient>();
                var record = await db.Queryable<DouyinLiveRecording>().InSingleAsync(active.Record.Id);
                if (record != null)
                {
                    record.Status = status;
                    record.EndedAt = DateTime.Now;
                    record.FileSize = fileSize;
                    record.Error = error == null ? null : VersionedError(ShortError(error));
                    await db.Updateable(record).ExecuteCommandAsync();
                }
                var room = await db.Queryable<DouyinLiveRoom>().InSingleAsync(active.RoomDbId);
                if (room != null)
                {
                    room.Status = status == "failed" ? "error" : "idle";
                    if (status == "failed")
                    {
                        room.LastError = VersionedError(ShortError(error));
                        _failedPause[active.RoomDbId] = DateTime.Now.ToString("yyyy-MM-dd");
                    }
                    await db.Updateable(room).ExecuteCommandAsync();
                }
                if (status == "failed")
                    Log.Warning("直播录制失败 {RoomId} exit={ExitCode} error={Error}", active.Record.RoomId, exitCode, errText);
                else
                    Log.Information("直播录制结束 {RoomId} status={Status} bytes={Size}", active.Record.RoomId, status, fileSize);
            }
            catch (Exception ex) { Log.Error(ex, "更新直播录制结束状态失败 {RecordId}", active.Record.Id); }
            finally { _active.TryRemove(active.RoomDbId, out _); }
        }

        public bool IsRecording(string roomDbId) => _active.ContainsKey(roomDbId);

        public void AllowAutoRestart(string roomDbId)
        {
            _manualStopped.TryRemove(roomDbId, out _);
            _failedPause.TryRemove(roomDbId, out _);
        }

        public async Task<bool> StopAsync(string roomDbId, bool suppressAutoRestart = false)
        {
            if (suppressAutoRestart) _manualStopped[roomDbId] = DateTime.Now.ToString("yyyy-MM-dd");
            if (!_active.TryGetValue(roomDbId, out var active)) return false;
            active.StopRequested = true;
            try
            {
                await active.Process.StandardInput.WriteAsync("q\n");
                await active.Process.StandardInput.FlushAsync();
                active.Process.StandardInput.Close();
            }
            catch { }
            var exited = false;
            try { exited = await Task.Run(() => active.Process.WaitForExit(12000)); } catch { }
            if (!exited)
            {
                try { if (!active.Process.HasExited) active.Process.Kill(true); } catch { }
            }
            // 等 MonitorAsync 落库完成
            for (var i = 0; i < 40 && _active.ContainsKey(roomDbId); i++) await Task.Delay(150);
            return true;
        }

        public async Task<DouyinLiveRecording> ConvertToMp4Async(string recordingId, CancellationToken ct = default)
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ISqlSugarClient>();
            var record = await db.Queryable<DouyinLiveRecording>().InSingleAsync(recordingId);
            if (record == null) throw new InvalidOperationException("录制记录不存在");
            if (record.Status == "recording") throw new InvalidOperationException("录制尚未结束，无法转换");
            if (!string.IsNullOrWhiteSpace(record.Mp4Path) && File.Exists(record.Mp4Path))
                return record;
            if (string.IsNullOrWhiteSpace(record.FilePath) || !File.Exists(record.FilePath))
                throw new InvalidOperationException("录制文件不存在");
            var input = UserPathGuard.ValidateFile(record.FilePath, "直播录屏文件");
            if (input.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
            {
                record.Mp4Path = input;
                await db.Updateable(record).ExecuteCommandAsync();
                return record;
            }
            var mp4Path = Path.ChangeExtension(input, ".mp4");
            try { mp4Path = UserPathGuard.ValidateFilePathForWrite(mp4Path, "直播录屏路径"); }
            catch (UserPathException ex) { throw new InvalidOperationException(ex.Message); }
            var temp = mp4Path + ".tmp.mp4";
            var psi = new ProcessStartInfo
            {
                FileName = FfmpegExecutable(),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var a in new[] { "-hide_banner", "-loglevel", "error", "-y", "-i", input, "-c", "copy", "-movflags", "+faststart", temp })
                psi.ArgumentList.Add(a);
            string err;
            int exitCode;
            using (var p = Process.Start(psi))
            {
                if (p == null) throw new InvalidOperationException("无法启动 FFmpeg");
                var stderr = ReadErrorTailAsync(p.StandardError);
                var stdout = DrainAsync(p.StandardOutput);
                await p.WaitForExitAsync(ct);
                await Task.WhenAll(stderr, stdout);
                exitCode = p.ExitCode;
                err = (await stderr).Trim();
            }
            if (exitCode != 0 || !File.Exists(temp) || new FileInfo(temp).Length == 0)
            {
                try { File.Delete(temp); } catch { }
                throw new InvalidOperationException("转换为 MP4 失败：" + (string.IsNullOrWhiteSpace(err) ? "FFmpeg 返回错误" : ShortError(err)));
            }
            File.Move(temp, mp4Path, true);
            record.Mp4Path = mp4Path;
            await db.Updateable(record).ExecuteCommandAsync();
            return record;
        }

        private static string SanitizeFileName(string name)
        {
            var invalid = Path.GetInvalidFileNameChars().Concat(new[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|' }).ToHashSet();
            var chars = (name ?? "直播").Trim().Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c).ToArray();
            var result = new string(chars).Trim().Trim('.');
            if (string.IsNullOrWhiteSpace(result)) result = "直播";
            return result.Length > 60 ? result[..60] : result;
        }

        private static async Task<string> ReadErrorTailAsync(StreamReader reader)
        {
            const int limit = 8192;
            var result = new StringBuilder();
            var buffer = new char[4096];
            int count;
            while ((count = await reader.ReadAsync(buffer, 0, buffer.Length)) > 0)
            {
                result.Append(buffer, 0, count);
                if (result.Length > limit) result.Remove(0, result.Length - limit);
            }
            return result.ToString();
        }

        private static async Task DrainAsync(StreamReader reader)
        {
            var buffer = new char[4096];
            while (await reader.ReadAsync(buffer, 0, buffer.Length) > 0) { }
        }
    }
}
