using SqlSugar;

namespace dy.net.model.entity
{
    /// <summary>续火花发送成功记录（成功日记）</summary>
    [SugarTable("dy_spark_success_log")]
    [SqlSugar.SugarIndex("idx_spark_success_cookie", nameof(CookieId), OrderByType.Asc)]
    public class DouyinSparkSuccessLog
    {
        [SugarColumn(IsPrimaryKey = true, Length = 32)]
        public string Id { get; set; }
        [SugarColumn(Length = 32)]
        public string CookieId { get; set; }
        [SugarColumn(Length = 32, IsNullable = true)]
        public string TargetId { get; set; }
        [SugarColumn(Length = 200)]
        public string FriendName { get; set; }
        [SugarColumn(ColumnDataType = "TEXT", IsNullable = true)]
        public string Message { get; set; }
        [SugarColumn(Length = 10, IsNullable = true)]
        public string SentDate { get; set; }
        public DateTime SentAt { get; set; }
    }
}
