using System.Text;

namespace dy.net.utils
{
    /// <summary>
    /// 抖音授权里各类下载路径的统一后缀规则：用户填写根目录即可，自动落到各自分类子目录，
    /// 避免收藏、喜欢、关注、合集、短剧（短视频）、录屏混在同一个目录里。
    /// </summary>
    public static class DouyinPathLayout
    {
        public const string CollectSuffix = "收藏";
        public const string FavoriteSuffix = "喜欢";
        public const string FollowSuffix = "关注";
        public const string MixSuffix = "合集";
        public const string SeriesSuffix = "短剧";
        public const string LiveSuffix = "录屏";
        public const string AudioSuffix = "音频导出";

        private static readonly HashSet<string> CategorySuffixes = new(StringComparer.OrdinalIgnoreCase)
        {
            CollectSuffix, FavoriteSuffix, FollowSuffix, MixSuffix, SeriesSuffix, LiveSuffix, AudioSuffix,
            // 兼容用户手写的其他叫法，避免重复嵌套分类目录。
            "collect", "favorite", "favourites", "follow", "followed", "mix", "series", "live", "live-recordings"
        };

        /// <summary>确保路径以指定分类目录结尾；已有其他分类后缀时替换为该分类，重复调用结果不变。</summary>
        public static string EnsureSuffix(string path, string suffix)
        {
            if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(suffix)) return path;
            var trimmed = TrimEndSeparators(path.Trim());
            if (string.IsNullOrEmpty(trimmed)) return trimmed + suffix;

            var name = GetLastSegment(trimmed);
            if (string.Equals(name, suffix, StringComparison.OrdinalIgnoreCase)) return trimmed;

            var parent = TrimEndSeparators(GetParent(trimmed));
            if (CategorySuffixes.Contains(name) && !string.IsNullOrEmpty(parent))
                return Combine(parent, suffix);

            return Combine(trimmed, suffix);
        }

        /// <summary>根据收藏路径推导同级分类目录（用于合集/短剧留空时与收藏目录区分开）。</summary>
        public static string SiblingCategoryPath(string referencePath, string suffix)
        {
            if (string.IsNullOrWhiteSpace(referencePath)) return null;
            var trimmed = TrimEndSeparators(referencePath.Trim());
            var name = GetLastSegment(trimmed);
            var parent = TrimEndSeparators(GetParent(trimmed));
            if (CategorySuffixes.Contains(name) && !string.IsNullOrEmpty(parent))
                return Combine(parent, suffix);
            return Combine(trimmed, suffix);
        }

        private static string TrimEndSeparators(string path)
        {
            if (string.IsNullOrEmpty(path)) return path;
            var root = GetRoot(path);
            var trimmed = path.TrimEnd('/', '\\');
            return string.IsNullOrEmpty(trimmed) ? root : trimmed;
        }

        private static string GetRoot(string path)
        {
            try
            {
                var root = Path.GetPathRoot(path);
                return string.IsNullOrEmpty(root) ? string.Empty : root;
            }
            catch { return string.Empty; }
        }

        private static char Separator(string path)
        {
            if (path.Contains('\\') && !path.Contains('/')) return '\\';
            return '/';
        }

        private static string Combine(string parent, string child)
        {
            if (string.IsNullOrEmpty(parent)) return child;
            var sep = Separator(parent);
            var trimmed = parent.TrimEnd('/', '\\');
            if (trimmed.Length == 0) return sep + child;
            return trimmed + sep + child;
        }

        private static string GetParent(string path)
        {
            var idx = path.LastIndexOfAny(new[] { '/', '\\' });
            if (idx < 0) return string.Empty;
            if (idx == 0) return path[..1];
            return path[..idx];
        }

        private static string GetLastSegment(string path)
        {
            var idx = path.LastIndexOfAny(new[] { '/', '\\' });
            return idx < 0 ? path : path[(idx + 1)..];
        }
    }
}
