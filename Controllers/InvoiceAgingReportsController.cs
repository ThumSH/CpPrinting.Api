using System.Globalization;
using CpPrinting.Api.Data;
using CpPrinting.Api.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CpPrinting.Api.Controllers;

// Read-only report. Does not alter settlement or tax invoice behavior.
[ApiController]
[Route("api/invoice-receivables/reports")]
[Authorize(Roles = "Admin,SuperAdmin,Accounts")]
public sealed class InvoiceAgingReportsController : ControllerBase
{
    private readonly AppDbContext _db;
    public InvoiceAgingReportsController(AppDbContext db) => _db = db;

    // Example: GET /api/invoice-receivables/reports/aged?from=2026-01-01&to=2026-12-14&mode=outstanding
    // mode=outstanding: all invoices issued by 'to', irrespective of 'from'.
    // mode=issued: invoices issued during [from,to].
    // In both modes, amounts and aging reflect the balance as of 'to'.
    [HttpGet("aged")]
    public async Task<ActionResult<AgedReceivablesReportDto>> GetAged(
        [FromQuery] string from,
        [FromQuery] string to,
        [FromQuery] string mode = "outstanding",
        [FromQuery] string? customerId = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryDate(from, out var fromDate) || !TryDate(to, out var asOfDate))
            return BadRequest("From and To must use yyyy-MM-dd.");
        if (fromDate > asOfDate)
            return BadRequest("From date must not be later than To date.");
        if (mode is not ("outstanding" or "issued"))
            return BadRequest("Mode must be 'outstanding' or 'issued'.");

        var customers = await _db.Customers.AsNoTracking()
            .OrderBy(c => c.CustomerCode).ToListAsync(cancellationToken);
        if (!string.IsNullOrWhiteSpace(customerId))
        {
            customers = customers.Where(c => c.Id == customerId).ToList();
            if (customers.Count == 0) return NotFound("Customer not found.");
        }

        // Existing TaxInvoice.InvoiceDate is an ISO-formatted string; validate each value before using it.
        var invoices = await _db.TaxInvoices.AsNoTracking()
            .ToListAsync(cancellationToken);
        var included = new List<(TaxInvoice invoice, DateOnly issued)>();
        var issues = new List<ReportReviewItemDto>();
        foreach (var invoice in invoices)
        {
            if (!TryDate(invoice.InvoiceDate, out var issued))
            {
                issues.Add(new ReportReviewItemDto { InvoiceNumber = invoice.InvoiceNumber,
                    Reason = "Invalid invoice date; excluded from dated report." });
                continue;
            }
            if (issued > asOfDate || (mode == "issued" && issued < fromDate)) continue;
            included.Add((invoice, issued));
        }

        var selectedIds = included.Select(x => x.invoice.Id).ToHashSet(StringComparer.Ordinal);
        var payments = await _db.InvoiceSettlementItems.AsNoTracking()
            .Include(x => x.Receipt)
            .Where(x => selectedIds.Contains(x.TaxInvoiceId))
            .ToListAsync(cancellationToken);
        var paymentsByInvoice = payments.GroupBy(x => x.TaxInvoiceId)
            .ToDictionary(x => x.Key, x => x.ToList(), StringComparer.Ordinal);

        var rows = new List<AgedReceivableInvoiceDto>();
        foreach (var (invoice, issued) in included)
        {
            // Existing invoices have no CustomerId; protect against duplicate or ambiguous matches.
            var matches = customers.Where(c => MatchesCustomer(invoice, c)).ToList();
            if (matches.Count == 0)
            {
                if (string.IsNullOrWhiteSpace(customerId))
                    issues.Add(new ReportReviewItemDto { InvoiceNumber = invoice.InvoiceNumber,
                        Reason = "No matching registered customer; excluded from totals." });
                continue;
            }
            if (matches.Count > 1)
            {
                issues.Add(new ReportReviewItemDto { InvoiceNumber = invoice.InvoiceNumber,
                    Reason = "Matches more than one customer; excluded to prevent double-counting." });
                continue;
            }
            if (!TryAmount(invoice, out var currency, out var original))
            {
                issues.Add(new ReportReviewItemDto { InvoiceNumber = invoice.InvoiceNumber,
                    Reason = "Invalid invoice amount; excluded from totals." });
                continue;
            }

            var allPayments = paymentsByInvoice.GetValueOrDefault(invoice.Id) ?? new List<InvoiceSettlementItem>();
            if (allPayments.Any(x => x.Receipt == null))
            {
                issues.Add(new ReportReviewItemDto { InvoiceNumber = invoice.InvoiceNumber,
                    Reason = "Settlement item has a missing receipt; excluded from totals." });
                continue;
            }
            // Apply only payments dated on or before the report cut-off.
            // A future settlement must not erase an earlier USD outstanding balance.
            var paymentsAsOf = allPayments
                .Where(x => x.Receipt!.PaymentDate <= asOfDate)
                .ToList();
            if (paymentsAsOf.Any(x => !string.Equals(x.Receipt!.Currency, "USD",
                    StringComparison.OrdinalIgnoreCase)))
            {
                // Historical LKR receipts are not convertible into a USD payment without
                // an approved exchange rate/payment allocation. Do not misstate the balance.
                issues.Add(new ReportReviewItemDto { InvoiceNumber = invoice.InvoiceNumber,
                    Reason = "Existing settlement receipt uses LKR; its USD payment amount must be reconciled. " +
                             "Invoice excluded from USD totals until reviewed." });
                continue;
            }

            var paid = paymentsAsOf.Sum(x => x.AmountPaid);
            var due = decimal.Round(original - paid, 2, MidpointRounding.AwayFromZero);
            if (due < 0m || paid < 0m)
            {
                issues.Add(new ReportReviewItemDto { InvoiceNumber = invoice.InvoiceNumber,
                    Reason = "Payment exceeds invoice total or is negative; excluded from totals." });
                continue;
            }
            var daysOverdue = asOfDate.DayNumber - issued.AddDays(30).DayNumber;
            rows.Add(new AgedReceivableInvoiceDto
            {
                CustomerId = matches[0].Id,
                CustomerCode = matches[0].CustomerCode,
                CustomerName = matches[0].CustomerName,
                InvoiceId = invoice.Id,
                InvoiceNumber = invoice.InvoiceNumber,
                InvoiceDate = invoice.InvoiceDate,
                DateDue = issued.AddDays(30).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                Currency = currency,
                OriginalAmount = original,
                PaidAsOf = paid,
                AmountDue = due,
                AgeBand = due == 0m ? "Settled" : daysOverdue <= 0 ? "NotDue"
                    : daysOverdue <= 30 ? "0-30" : daysOverdue <= 60 ? "31-60"
                    : daysOverdue <= 90 ? "61-90" : "90+"
            });
        }

        var customerTotals = rows.GroupBy(r => new { r.CustomerId, r.CustomerCode, r.CustomerName, r.Currency })
            .Select(g => Summary(g, g.Key.Currency, g.Key.CustomerId, g.Key.CustomerCode, g.Key.CustomerName))
            .OrderBy(x => x.CustomerCode).ThenBy(x => x.Currency).ToList();
        var grandTotals = rows.GroupBy(r => r.Currency)
            .Select(g => Summary(g, g.Key)).OrderBy(x => x.Currency).ToList();

        return Ok(new AgedReceivablesReportDto
        {
            From = from, To = to, Mode = mode,
            CustomerId = customerId ?? string.Empty,
            CustomerTotals = customerTotals,
            GrandTotals = grandTotals,
            Invoices = rows.OrderBy(r => r.CustomerCode).ThenBy(r => r.InvoiceDate).ThenBy(r => r.InvoiceNumber).ToList(),
            ReviewItems = issues
        });
    }

    private static AgedReceivableTotalDto Summary(IEnumerable<AgedReceivableInvoiceDto> rows, string currency,
        string customerId = "", string customerCode = "", string customerName = "")
    {
        var list = rows.ToList();
        return new AgedReceivableTotalDto
        {
            CustomerId = customerId, CustomerCode = customerCode, CustomerName = customerName,
            Currency = currency, InvoiceCount = list.Count,
            TotalInvoiced = list.Sum(x => x.OriginalAmount), PaidAsOf = list.Sum(x => x.PaidAsOf),
            AmountDue = list.Sum(x => x.AmountDue),
            NotDue = Bucket("NotDue"), Days0To30 = Bucket("0-30"),
            Days31To60 = Bucket("31-60"), Days61To90 = Bucket("61-90"), Over90Days = Bucket("90+")
        };
        decimal Bucket(string band) => list.Where(x => x.AgeBand == band).Sum(x => x.AmountDue);
    }

    private static bool TryDate(string? value, out DateOnly date) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out date);

    // This dedicated ALL-CUSTOMER report uses the original USD amount for EVERY invoice.
    // TotalAmountIncludingVatLkr is a reference conversion, not a second debt.
    // Do not change existing settlement or individual Customer Receivables logic here.
    private static bool TryAmount(TaxInvoice invoice, out string currency, out decimal amount)
    {
        currency = "USD";
        var raw = invoice.TotalAmountIncludingVat?.Trim() ?? "";
        var ok = decimal.TryParse(raw, NumberStyles.Number,
            CultureInfo.InvariantCulture, out amount);
        if (ok) amount = decimal.Round(amount, 2, MidpointRounding.AwayFromZero);
        return ok && amount >= 0m;
    }

    private static bool MatchesCustomer(TaxInvoice invoice, Customer customer)
    {
        var tin = customer.TinNumber?.Trim() ?? "";
        var invoiceTin = invoice.PurchaserTin?.Trim() ?? "";
        if (tin.Length > 0 && invoiceTin.Length > 0)
            return string.Equals(tin, invoiceTin, StringComparison.OrdinalIgnoreCase);
        return string.Equals(invoice.PurchaserName?.Trim(), customer.CustomerName?.Trim(), StringComparison.OrdinalIgnoreCase);
    }
}

public sealed class AgedReceivablesReportDto
{
    public string From { get; set; } = "";
    public string To { get; set; } = "";
    public string Mode { get; set; } = "";
    public string CustomerId { get; set; } = "";
    public List<AgedReceivableTotalDto> CustomerTotals { get; set; } = new();
    public List<AgedReceivableTotalDto> GrandTotals { get; set; } = new();
    public List<AgedReceivableInvoiceDto> Invoices { get; set; } = new();
    public List<ReportReviewItemDto> ReviewItems { get; set; } = new();
}

public sealed class AgedReceivableTotalDto
{
    public string CustomerId { get; set; } = "";
    public string CustomerCode { get; set; } = "";
    public string CustomerName { get; set; } = "";
    public string Currency { get; set; } = "";
    public int InvoiceCount { get; set; }
    public decimal TotalInvoiced { get; set; }
    public decimal PaidAsOf { get; set; }
    public decimal AmountDue { get; set; }
    public decimal NotDue { get; set; }
    public decimal Days0To30 { get; set; }
    public decimal Days31To60 { get; set; }
    public decimal Days61To90 { get; set; }
    public decimal Over90Days { get; set; }
}

public sealed class AgedReceivableInvoiceDto
{
    public string CustomerId { get; set; } = "";
    public string CustomerCode { get; set; } = "";
    public string CustomerName { get; set; } = "";
    public string InvoiceId { get; set; } = "";
    public string InvoiceNumber { get; set; } = "";
    public string InvoiceDate { get; set; } = "";
    public string DateDue { get; set; } = "";
    public string Currency { get; set; } = "";
    public decimal OriginalAmount { get; set; }
    public decimal PaidAsOf { get; set; }
    public decimal AmountDue { get; set; }
    public string AgeBand { get; set; } = "";
}

public sealed class ReportReviewItemDto
{
    public string InvoiceNumber { get; set; } = "";
    public string Reason { get; set; } = "";
}
