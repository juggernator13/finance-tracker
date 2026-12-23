namespace Finance.ReportsBudgets;

// Импорт, суммы которого уже учтены в отчётах
public class ProcessedBatch
{
    public Guid BatchId { get; set; }
    public DateTime ProcessedAt { get; set; }
}
