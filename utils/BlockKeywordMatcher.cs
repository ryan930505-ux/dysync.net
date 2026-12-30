using System;

namespace dy.net.utils
{
    /// <summary>
    /// 下载黑名单关键词匹配：标题中包含任意一个关键词即视为命中。
    /// </summary>
    public static class BlockKeywordMatcher
    {
        private static readonly char[] Separators = { '\n', '\r', ',', '，', ';', '；', '|' };

        public static string[] Parse(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return Array.Empty<string>();

            return raw.Split(Separators, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim())
                .Where(x => x.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        /// <summary>返回第一个命中的关键词；未命中返回 null。</summary>
        public static string FirstMatch(string raw, params string[] texts)
        {
            var keywords = Parse(raw);
            if (keywords.Length == 0 || texts == null || texts.Length == 0)
                return null;

            foreach (var keyword in keywords)
            {
                foreach (var text in texts)
                {
                    if (!string.IsNullOrEmpty(text) && text.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0)
                        return keyword;
                }
            }
            return null;
        }
    }
}
