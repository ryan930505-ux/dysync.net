using System.Text.RegularExpressions;

namespace dy.net.utils
{
    /// <summary>
    /// 应用版本号统一出口：后台错误提示与版本展示均从这里取值，避免多处硬编码不一致。
    /// </summary>
    public static class AppVersion
    {
        public const string Number = "0.3.82";

        public static string Display => "v" + Number;

        /// <summary>给错误提示统一加版本前缀；已有版本前缀时不重复添加。</summary>
        public static string PrefixError(string message)
        {
            var text = string.IsNullOrWhiteSpace(message) ? "请求失败" : message.Trim();
            if (Regex.IsMatch(text, @"^v\d+(\.\d+)+：")) return text;
            return Display + "：" + text;
        }
    }
}
