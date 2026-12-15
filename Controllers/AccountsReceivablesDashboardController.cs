using System.Globalization;
using CpPrinting.Api.Data;
using CpPrinting.Api.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CpPrinting.Api.Controllers;

[ApiController]
[Route("api/accounts-receivables-dashboard")]
[Authorize(Roles = "Admin,SuperAdmin,Accounts")]
public sealed class AccountsReceivablesDashboardController : ControllerBase
{
    private readonly AppDbContext _db;
    public AccountsReceivablesDashboardController(AppDbContext db) => _db = db;

    // Read-only USD accounting snapshot. LKR conversions are never counted as receivables.
    [HttpGet]
    public async Task<ActionResult<AccountsReceivablesDashboardDto>> Get()
    {
        // Sri Lanka currently uses UTC+05:30 without seasonal adjustments.
        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddMinutes(330));
        var monthStart = new DateOnly(today.Year, today.Month, 1);
        var customers = await _db.Customers.AsNoTracking().ToListAsync();
        var invoices = await _db.TaxInvoices.AsNoTracking().ToListAsync();
        var payments = await _db.InvoiceSettlementItems.AsNoTracking()
            .Include(x => x.Receipt).ToListAsync();
        var byInvoice = payments.GroupBy(x => x.TaxInvoiceId)
            .ToDictionary(x => x.Key, x => x.ToList(), StringComparer.Ordinal);

        var result = new AccountsReceivablesDashboardDto
        {
            AsOf = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            MonthStart = monthStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
        };
        var customerBalances = new Dictionary<string, AccountsCustomerBalanceDto>(StringComparer.Ordinal);

        foreach (var invoice in invoices)
        {
            if (!DateOnly.TryParseExact(invoice.InvoiceDate, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var issued) || issued > today)
            {
                result.ReviewCount++;
                continue;
            }

            var matches = customers.Where(c => MatchesCustomer(invoice, c)).Take(2).ToList();
            if (matches.Count != 1)
            {
                result.ReviewCount++;
                continue;
            }
            if (!decimal.TryParse(invoice.TotalAmountIncludingVat?.Trim(), NumberStyles.Number,
                    CultureInfo.InvariantCulture, out var original) || original < 0m)
            {
                result.ReviewCount++;
                continue;
            }
            original = decimal.Round(original, 2, MidpointRounding.AwayFromZero);
            var all = byInvoice.GetValueOrDefault(invoice.Id) ?? new List<InvoiceSettlementItem>();
            // Never mix a historical LKR receipt with a USD debt without reconciliation.
            if (all.Any(p => p.Receipt == null || !string.Equals(p.Receipt.Currency, "USD", StringComparison.OrdinalIgnoreCase)))
            {
                result.ReviewCount++;
                continue;
            }
            var paidAsOf = all.Where(p => p.Receipt!.PaymentDate <= today).Sum(p => p.AmountPaid);
            var due = original - paidAsOf;
            if (paidAsOf < 0m || due < 0m)
            {
                result.ReviewCount++;
                continue;
            }
            var cust = matches[0];
            if (!customerBalances.TryGetValue(cust.Id, out var balance))
            {
                balance = new AccountsCustomerBalanceDto
                {
                    CustomerId = cust.Id, CustomerCode = cust.CustomerCode, CustomerName = cust.CustomerName
                };
                customerBalances.Add(cust.Id, balance);
            }

            result.TotalInvoicedUsd += original;
            result.TotalCollectedUsd += paidAsOf;
            result.AllTimeOutstandingUsd += due;
            if (issued >= monthStart)
            {
                result.MonthInvoicedUsd += original;
                result.MonthOutstandingUsd += due; // Unpaid balance on invoices issued this month
            }
            if (due > 0m)
            {
                result.OutstandingInvoiceCount++;
                balance.OutstandingUsd += due;
                balance.InvoiceCount++;
                var days = today.DayNumber - issued.AddDays(30).DayNumber;
                if (days <= 0) result.NotDueUsd += due;
                else if (days <= 30) result.Days0To30Usd += due;
                else if (days <= 60) result.Days31To60Usd += due;
                else if (days <= 90) result.Days61To90Usd += due;
                else result.Over90DaysUsd += due;
            }
            else if (original > 0m)
            {
                result.SettledInvoiceCount++;
            }
            foreach (var p in all.Where(p => p.Receipt!.PaymentDate >= monthStart && p.Receipt.PaymentDate <= today))
            {
                result.MonthCollectedUsd += p.AmountPaid;
                result.MonthPaymentCount++;
            }
        }

        result.CustomerCountWithOutstanding = customerBalances.Values.Count(c => c.OutstandingUsd > 0);
        result.TopCustomers = customerBalances.Values.Where(c => c.OutstandingUsd > 0)
            .OrderByDescending(c => c.OutstandingUsd).ThenBy(c => c.CustomerName)
            .Take(8).ToList();
        return Ok(result);
    }

    private static bool MatchesCustomer(TaxInvoice i, Customer c)
    {
        var tin = c.TinNumber?.Trim() ?? "";
        var invoiceTin = i.PurchaserTin?.Trim() ?? "";
        if (tin.Length > 0 && invoiceTin.Length > 0)
            return string.Equals(tin, invoiceTin, StringComparison.OrdinalIgnoreCase);
        return string.Equals(i.PurchaserName?.Trim(), c.CustomerName?.Trim(), StringComparison.OrdinalIgnoreCase);
    }
}

public sealed class AccountsReceivablesDashboardDto
{
    public string AsOf { get; set; } = "";
    public string MonthStart { get; set; } = "";
    public decimal MonthOutstandingUsd { get; set; }
    public decimal AllTimeOutstandingUsd { get; set; }
    public decimal MonthCollectedUsd { get; set; }
    public decimal TotalCollectedUsd { get; set; }
    public decimal MonthInvoicedUsd { get; set; }
    public decimal TotalInvoicedUsd { get; set; }
    public int OutstandingInvoiceCount { get; set; }
    public int SettledInvoiceCount { get; set; }
    public int MonthPaymentCount { get; set; }
    public int CustomerCountWithOutstanding { get; set; }
    public int ReviewCount { get; set; }
    public decimal NotDueUsd { get; set; }
    public decimal Days0To30Usd { get; set; }
    public decimal Days31To60Usd { get; set; }
    public decimal Days61To90Usd { get; set; }
    public decimal Over90DaysUsd { get; set; }
    public List<AccountsCustomerBalanceDto> TopCustomers { get; set; } = new();
}

public sealed class AccountsCustomerBalanceDto
{
    public string CustomerId { get; set; } = "";
    public string CustomerCode { get; set; } = "";
    public string CustomerName { get; set; } = "";
    public decimal OutstandingUsd { get; set; }
    public int InvoiceCount { get; set; }
}
