using dy.net.model.entity;

namespace dy.net.model.dto
{
    public static class DatabaseKinds
    {
        public const string Sqlite = "Sqlite";
        public const string MySql = "MySql";
        public const string PostgreSql = "PostgreSql";

        public static bool IsSupported(string value) =>
            string.Equals(value, Sqlite, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value, MySql, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value, PostgreSql, StringComparison.OrdinalIgnoreCase);

        public static string Normalize(string value)
        {
            if (string.Equals(value, MySql, StringComparison.OrdinalIgnoreCase)) return MySql;
            if (string.Equals(value, PostgreSql, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "Postgres", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "PgSql", StringComparison.OrdinalIgnoreCase)) return PostgreSql;
            return Sqlite;
        }
    }

    public class DatabaseSettings
    {
        public string DbType { get; set; } = DatabaseKinds.Sqlite;
        public string ConnectionString { get; set; } = string.Empty;
    }

    public class DeskInitRequest : DouyinCookie
    {
    }
}
