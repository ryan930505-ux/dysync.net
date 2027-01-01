using dy.net.model.dto;
using dy.net.model.entity;
using Newtonsoft.Json;
using Serilog;

namespace dy.net.utils
{
    /// <summary>删除视频记录对应的全部文件（视频、动态片段、图文/音频文件、封面、NFO），并向上清理空目录。</summary>
    public static class VideoFileCleaner
    {
        public sealed class VideoFileCleanupResult
        {
            public int DeletedCount { get; set; }
            public List<string> DeletedPaths { get; } = new();
            public List<string> Errors { get; } = new();
            public bool Success => Errors.Count == 0;
        }

        public static int DeleteVideoFiles(DouyinVideo video)
        {
            return DeleteVideoFilesWithResult(video).DeletedCount;
        }

        public static VideoFileCleanupResult DeleteVideoFilesWithResult(
            DouyinVideo video,
            IEnumerable<string> extraCandidates = null)
        {
            var result = new VideoFileCleanupResult();
            if (video == null) return result;

            var candidates = new List<string>();
            if (!string.IsNullOrWhiteSpace(video.VideoSavePath))
            {
                candidates.Add(video.VideoSavePath);
                var nfo = Path.ChangeExtension(video.VideoSavePath, ".nfo");
                if (!string.IsNullOrWhiteSpace(nfo)) candidates.Add(nfo);
            }

            if (!string.IsNullOrWhiteSpace(video.SavedFiles))
            {
                try
                {
                    var files = JsonConvert.DeserializeObject<List<string>>(video.SavedFiles);
                    if (files != null) candidates.AddRange(files.Where(x => !string.IsNullOrWhiteSpace(x)));
                }
                catch (Exception ex) { Log.Debug(ex, "解析 SavedFiles 失败：VideoId={VideoId}", video.Id); }
            }

            if (!string.IsNullOrWhiteSpace(video.DynamicVideos))
            {
                try
                {
                    var clips = JsonConvert.DeserializeObject<List<DouyinMergeVideoDto>>(video.DynamicVideos);
                    if (clips != null) candidates.AddRange(clips.Select(x => x?.Path).Where(x => !string.IsNullOrWhiteSpace(x)));
                }
                catch (Exception ex) { Log.Debug(ex, "解析 DynamicVideos 失败：VideoId={VideoId}", video.Id); }
            }

            // 合集/短剧的封面和 tvshow.nfo/poster.jpg 是目录共享资源，不能随单集删除。
            if (video.ViedoType != VideoTypeEnum.dy_mix &&
                video.ViedoType != VideoTypeEnum.dy_series &&
                !string.IsNullOrWhiteSpace(video.VideoCoverSavePath))
            {
                candidates.Add(video.VideoCoverSavePath);
            }

            try
            {
                // 兼容旧记录：SavedFiles 缺失时，按作品目录和历史命名规则补全图文/音频等伴生文件。
                candidates.AddRange(WorkFileInventory.Discover(video));
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "发现视频伴生文件失败：VideoId={VideoId}", video.Id);
            }

            if (extraCandidates != null)
                candidates.AddRange(extraCandidates.Where(x => !string.IsNullOrWhiteSpace(x)));

            var distinctCandidates = candidates
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim())
                .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
                .ToList();

            foreach (var candidate in distinctCandidates)
            {
                try
                {
                    var safePath = UserPathGuard.ValidateFile(candidate, "视频文件路径", mustExist: false);
                    if (!File.Exists(safePath)) continue;
                    File.Delete(safePath);
                    result.DeletedPaths.Add(safePath);
                    result.DeletedCount++;
                }
                catch (UserPathException ex)
                {
                    var message = $"{candidate}：{ex.Message}";
                    result.Errors.Add(message);
                    Log.Warning("跳过不安全的视频文件删除：{Path}，{Reason}", candidate, ex.Message);
                }
                catch (Exception ex)
                {
                    var message = $"{candidate}：{ex.Message}";
                    result.Errors.Add(message);
                    Log.Warning(ex, "删除视频关联文件失败：{Path}", candidate);
                }
            }

            // 主文件所在目录开始向上清理，避免只删掉文件却留下“作者/作品”多层空文件夹。
            foreach (var candidate in distinctCandidates)
                EmptyDirectoryCleaner.PruneEmptyParents(candidate);

            return result;
        }
    }
}
