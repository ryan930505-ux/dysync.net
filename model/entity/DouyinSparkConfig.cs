using SqlSugar;

namespace dy.net.model.entity
{
    [SugarTable("dy_spark_config")]
    public class DouyinSparkConfig
    {
        /// <summary>对应抖音授权账号（dy_cookie.Id）</summary>
        [SugarColumn(IsPrimaryKey = true, Length = 32)]
        public string Id { get; set; }
        public bool Enabled { get; set; }
        [SugarColumn(Length = 5, IsNullable = true)]
        public string StartTime { get; set; } = "08:00";
        [SugarColumn(Length = 5, IsNullable = true)]
        public string EndTime { get; set; } = "22:00";
        [SugarColumn(ColumnDataType = "TEXT", IsNullable = true)]
        public string MessageVariants { get; set; }
        public int IntervalMinSeconds { get; set; } = 15;
        public int IntervalMaxSeconds { get; set; } = 45;
        public bool RandomOrder { get; set; } = true;
        [SugarColumn(Length = 10, IsNullable = true)]
        public string LastRunDate { get; set; }
        [SugarColumn(IsNullable = true)]
        public DateTime? LastRunAt { get; set; }
        [SugarColumn(Length = 500, IsNullable = true)]
        public string LastRunSummary { get; set; }
        [SugarColumn(Length = 500, IsNullable = true)]
        public string LastError { get; set; }
    }
}
