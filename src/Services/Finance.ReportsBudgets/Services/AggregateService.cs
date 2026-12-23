using Finance.Contracts;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Finance.ReportsBudgets;

public class AggregateService(ReportsDbContext db)
{
    // Без транзакции повтор после ошибки прибавил бы суммы ещё раз. InMemory в unit-тестах транзакции не поддерживает.
    public async Task<IDbContextTransaction?> BeginAsync()
    {
        return db.Database.IsRelational() ? await db.Database.BeginTransactionAsync() : null;
    }

    // false, если этот импорт уже учтён: RabbitMQ может доставить сообщение повторно
    public async Task<bool> TryStartBatchAsync(Guid batchId)
    {
        if (await db.ProcessedBatches.AnyAsync(p => p.BatchId == batchId))
        {
            return false;
        }

        db.ProcessedBatches.Add(new ProcessedBatch { BatchId = batchId, ProcessedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        return true;
    }

    public async Task<List<AggregateChange>> ApplyAsync(Guid userId, IEnumerable<CategorizedItem> items)
    {
        var changes = new List<AggregateChange>();

        var groups = items
            .Where(i => i.Amount != 0)
            .GroupBy(i => (i.CategoryId, i.Date.Year, i.Date.Month));

        foreach (var group in groups)
        {
            var (categoryId, year, month) = group.Key;

            decimal expense = group.Where(i => i.Amount < 0).Sum(i => -i.Amount);
            decimal income = group.Where(i => i.Amount > 0).Sum(i => i.Amount);
            string name = group.First().CategoryName;

            var row = await db.MonthlyTotals.FirstOrDefaultAsync(t =>
                t.UserId == userId && t.CategoryId == categoryId && t.Year == year && t.Month == month);

            if (row == null)
            {
                row = new MonthlyTotal
                {
                    Id = Guid.NewGuid(),
                    UserId = userId,
                    CategoryId = categoryId,
                    Year = year,
                    Month = month
                };
                db.MonthlyTotals.Add(row);
            }

            decimal before = row.Expense;
            row.Expense += expense;
            row.Income += income;
            row.CategoryName = name;

            changes.Add(new AggregateChange(categoryId, name, year, month, before, row.Expense));
        }

        await db.SaveChangesAsync();
        return changes;
    }
}