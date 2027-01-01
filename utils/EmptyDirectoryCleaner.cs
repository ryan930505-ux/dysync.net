using Serilog;

namespace dy.net.utils
{
    /// <summary>删除视频文件后，仅向上清理本次文件产生的空目录，避免留下作者/作品空层。</summary>
    public static class EmptyDirectoryCleaner
    {
        private static readonly HashSet<string> ProtectedLeafNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "收藏", "喜欢", "关注", "合集", "短剧", "录屏", "音频导出",
            "collect", "favorite", "favourites", "follow", "followed", "mix", "series", "custom-collect",
            "live", "live-recordings"
        };

        private static StringComparison PathComparison =>
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        public static void PruneEmptyParents(string fileOrDirectory, string stopAtRoot = null)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(fileOrDirectory)) return;

                var fullPath = Path.GetFullPath(fileOrDirectory);
                // 调用方通常在 File.Delete 之后才清理：此时文件已不存在，不能把“已删除的文件路径”误当成目录。
                var dir = Directory.Exists(fullPath)
                    ? fullPath
                    : Path.GetDirectoryName(fullPath);
                if (string.IsNullOrWhiteSpace(dir)) return;

                dir = Path.GetFullPath(dir);
                var stopRoot = string.IsNullOrWhiteSpace(stopAtRoot)
                    ? null
                    : Path.GetFullPath(stopAtRoot).TrimEnd(Path.DirectorySeparatorChar);

                var removedLevels = 0;
                while (Directory.Exists(dir) && removedLevels < 2)
                {
                    if (stopRoot != null &&
                        string.Equals(dir.TrimEnd(Path.DirectorySeparatorChar), stopRoot, PathComparison))
                        break;

                    var name = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar));
                    if (!string.IsNullOrWhiteSpace(name) && ProtectedLeafNames.Contains(name))
                        break;

                    var root = Path.GetPathRoot(dir);
                    if (!string.IsNullOrWhiteSpace(root) &&
                        string.Equals(dir.TrimEnd(Path.DirectorySeparatorChar),
                            root.TrimEnd(Path.DirectorySeparatorChar), PathComparison))
                        break;

                    if (Directory.EnumerateFileSystemEntries(dir).Any())
                        break;

                    Directory.Delete(dir, recursive: false);
                    removedLevels++;

                    var parent = Path.GetDirectoryName(dir);
                    if (string.IsNullOrWhiteSpace(parent) ||
                        string.Equals(parent, dir, PathComparison))
                        break;

                    dir = parent;
                }
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "清理空目录失败：{Path}", fileOrDirectory);
            }
        }
    }
}
