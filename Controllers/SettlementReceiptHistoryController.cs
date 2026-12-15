using System.Globalization;
using CpPrinting.Api.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CpPrinting.Api.Controllers;

// Read-only reporting: no change to settlement creation, invoice totals, or payment records.
[ApiController]
[Route("api/settlement-receipt-history")]
[Authorize(Roles = "Admin,SuperAdmin,Accounts")]
public sealed class SettlementReceiptHistoryController : ControllerBase
{
    private readonly AppDbContext _db;
    public SettlementReceiptHistoryController(AppDbContext db) => _db = db;

    // GET /api/settlement-receipt-history?customerId=&from=2026-01-01&to=2026-12-15&q=CPPS&page=1&pageSize=50
    [HttpGet]
    public async Task<ActionResult<SettlementHistoryResultDto>> Get(
        [FromQuery] string? customerId,
        [FromQuery] string? from,
        [FromQuery] string? to,
        [FromQuery] string? q,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50)
    {
        if (page is < 1 or > 1000000 || pageSize is < 1 or > 100)
            return BadRequest("Page must be positive and page size must be between 1 and 100.");
        if (!string.IsNullOrWhiteSpace(q) && q.Length > 100)
            return BadRequest("Search must be 100 characters or fewer.");

        DateOnly? fromDay = null, toDay = null;
        if (!string.IsNullOrWhiteSpace(from))
        {
            if (!DateOnly.TryParseExact(from, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var parsed))
                return BadRequest("From date must use yyyy-MM-dd.");
            fromDay = parsed;
        }
        if (!string.IsNullOrWhiteSpace(to))
        {
            if (!DateOnly.TryParseExact(to, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var parsed))
                return BadRequest("To date must use yyyy-MM-dd.");
            toDay = parsed;
        }
        if (fromDay.HasValue && toDay.HasValue && fromDay > toDay)
            return BadRequest("From date must be on or before To date.");

        var query = _db.InvoiceSettlementReceipts.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(customerId))
            query = query.Where(r => r.CustomerId == customerId);
        if (fromDay.HasValue)
            query = query.Where(r => r.PaymentDate >= fromDay.Value);
        if (toDay.HasValue)
            query = query.Where(r => r.PaymentDate <= toDay.Value);
        if (!string.IsNullOrWhiteSpace(q))
        {
            var term = q.Trim();
            query = query.Where(r => r.ReceiptNumber.Contains(term) ||
                r.Reference.Contains(term) ||
                r.Items.Any(i => i.InvoiceNumber.Contains(term)) ||
                (r.Customer != null &&
                    (r.Customer.CustomerName.Contains(term) || r.Customer.CustomerCode.Contains(term))));
        }

        var totalCount = await query.CountAsync();
        // Totals are calculated for ALL matching receipts, not just the visible page.
        // Historical non-USD receipts remain in their original currency.
        var currencyTotals = await query
            .SelectMany(r => r.Items.Select(i => new { r.Currency, i.AmountPaid }))
            .GroupBy(x => x.Currency)
            .Select(g => new SettlementHistoryCurrencyTotalDto
            {
                Currency = g.Key,
                AmountPaid = g.Sum(x => x.AmountPaid)
            })
            .OrderBy(x => x.Currency)
            .ToListAsync();

        var receipts = await query
            .Include(r => r.Customer)
            .Include(r => r.Items)
            .OrderByDescending(r => r.PaymentDate)
            .ThenByDescending(r => r.RecordedAt)
            .ThenBy(r => r.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();

        return Ok(new SettlementHistoryResultDto
        {
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize,
            CurrencyTotals = currencyTotals,
            Receipts = receipts.Select(r => new SettlementHistoryReceiptDto
            {
                Id = r.Id,
                CustomerId = r.CustomerId,
                CustomerCode = r.Customer?.CustomerCode ?? string.Empty,
                CustomerName = r.Customer?.CustomerName ?? string.Empty,
                PaymentDate = r.PaymentDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ReceiptNumber = r.ReceiptNumber,
                Reference = r.Reference,
                PaymentMethod = r.PaymentMethod,
                Currency = r.Currency,
                AmountPaid = r.Items.Sum(i => i.AmountPaid),
                RecordedBy = r.RecordedBy,
                OperatorName = r.OperatorName,
                RecordedAt = r.RecordedAt,
                Invoices = r.Items.OrderBy(i => i.InvoiceNumber).Select(i => new SettlementHistoryInvoiceDto
                {
                    InvoiceId = i.TaxInvoiceId,
                    InvoiceNumber = i.InvoiceNumber,
                    AmountPaid = i.AmountPaid
                }).ToList()
            }).ToList()
        });
    }
}

public sealed class SettlementHistoryResultDto
{
    public int TotalCount { get; set; }
    public int Page { get; set; }
    public int PageSize { get; set; }
    public List<SettlementHistoryCurrencyTotalDto> CurrencyTotals { get; set; } = new();
    public List<SettlementHistoryReceiptDto> Receipts { get; set; } = new();
}
public sealed class SettlementHistoryCurrencyTotalDto
{
    public string Currency { get; set; } = "USD";
    public decimal AmountPaid { get; set; }
}
public sealed class SettlementHistoryReceiptDto
{
    public string Id { get; set; } = string.Empty;
    public string CustomerId { get; set; } = string.Empty;
    public string CustomerCode { get; set; } = string.Empty;
    public string CustomerName { get; set; } = string.Empty;
    public string PaymentDate { get; set; } = string.Empty;
    public string ReceiptNumber { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
    public string PaymentMethod { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public decimal AmountPaid { get; set; }
    public string RecordedBy { get; set; } = string.Empty;
    public string OperatorName { get; set; } = string.Empty;
    public DateTime RecordedAt { get; set; }
    public List<SettlementHistoryInvoiceDto> Invoices { get; set; } = new();
}
public sealed class SettlementHistoryInvoiceDto
{
    public string InvoiceId { get; set; } = string.Empty;
    public string InvoiceNumber { get; set; } = string.Empty;
    public decimal AmountPaid { get; set; }
}
