using System.Globalization;
using CpPrinting.Api.Data;
using CpPrinting.Api.DTOs;
using CpPrinting.Api.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CpPrinting.Api.Controllers
{
    // Read-only endpoints: uses the settlement tables installed in Steps 1-2.
    // Nothing here edits existing invoices or receipts.
    [ApiController]
    [Route("api/invoice-receivables")]
    [Authorize(Roles = "Admin,SuperAdmin,Accounts")]
    public class InvoiceReceivablesController : ControllerBase
    {
        private readonly AppDbContext _context;

        public InvoiceReceivablesController(AppDbContext context)
        {
            _context = context;
        }

        // POST used for a bounded batch of IDs, rather than one HTTP call per row.
        [HttpPost("statuses")]
        public async Task<ActionResult<List<InvoicePaymentStatusDto>>> GetStatuses(
            [FromBody] InvoicePaymentStatusesRequestDto request)
        {
            if (request?.InvoiceIds == null || request.InvoiceIds.Count > 100)
                return BadRequest("Supply at most 100 invoice IDs.");

            var ids = request.InvoiceIds
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            if (ids.Count == 0)
                return Ok(new List<InvoicePaymentStatusDto>());

            var invoices = await _context.TaxInvoices.AsNoTracking()
                .Where(invoice => ids.Contains(invoice.Id))
                .ToListAsync();

            var settledIds = (await _context.InvoiceSettlementItems.AsNoTracking()
                .Where(item => ids.Contains(item.TaxInvoiceId))
                .Select(item => item.TaxInvoiceId)
                .ToListAsync()).ToHashSet(StringComparer.Ordinal);

            return Ok(invoices.Select(invoice => new InvoicePaymentStatusDto
            {
                InvoiceId = invoice.Id,
                Status = GetStatus(invoice, settledIds.Contains(invoice.Id))
            }).ToList());
        }

        // GET /api/invoice-receivables/customers/{customerId}?asOf=2026-12-14
        [HttpGet("customers/{customerId}")]
        public async Task<ActionResult<CustomerReceivablesDto>> GetCustomerReceivables(
            string customerId,
            [FromQuery] string? asOf = null)
        {
            DateOnly reportDate;
            if (string.IsNullOrWhiteSpace(asOf))
            {
                reportDate = DateOnly.FromDateTime(DateTime.UtcNow);
            }
            else if (!DateOnly.TryParseExact(asOf, "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out reportDate))
            {
                return BadRequest("As-of date must use yyyy-MM-dd.");
            }

            var customer = await _context.Customers.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == customerId);
            if (customer == null)
                return NotFound("Customer not found.");

            // TaxInvoices do not yet have a CustomerId. Match via nonempty TIN,
            // or exact purchaser name when at least one side lacks a TIN.
            // Never match by partial name or another customer's TIN.
            var name = customer.CustomerName.Trim();
            var tin = customer.TinNumber.Trim();
            var candidates = await _context.TaxInvoices.AsNoTracking()
                .Include(i => i.Items)
                .Where(i => i.PurchaserName == name ||
                    (tin != "" && i.PurchaserTin == tin))
                .ToListAsync();

            var invoices = candidates
                .Where(i => MatchesCustomer(i, customer))
                .OrderBy(i => i.InvoiceDate)
                .ThenBy(i => i.InvoiceNumber)
                .ToList();

            var ids = invoices.Select(i => i.Id).ToList();
            var payments = await _context.InvoiceSettlementItems.AsNoTracking()
                .Where(i => ids.Contains(i.TaxInvoiceId))
                .Select(i => new
                {
                    i.TaxInvoiceId,
                    i.AmountPaid,
                    i.ReceiptId,
                    Currency = i.Receipt!.Currency,
                    PaymentDate = i.Receipt!.PaymentDate,
                    ReceiptNumber = i.Receipt!.ReceiptNumber,
                    Reference = i.Receipt!.Reference,
                    PaymentMethod = i.Receipt!.PaymentMethod
                })
                .ToListAsync();
            var byInvoice = payments.ToDictionary(i => i.TaxInvoiceId, StringComparer.Ordinal);

            var rows = new List<CustomerReceivableInvoiceDto>();
            foreach (var invoice in invoices)
            {
                var hasAmount = TryReadAmount(invoice, out var currency, out var amount);
                var paid = byInvoice.TryGetValue(invoice.Id, out var payment);
                var status = paid ? "Settled" : !hasAmount ? "NeedsReview"
                    : amount == 0m ? "NoAmountDue" : "Unpaid";

                // Paid receipts retain a historical amount even if an old invoice
                // was modified before Step 2 added edit protection.
                if (paid && !hasAmount)
                {
                    currency = payment!.Currency;
                    amount = payment.AmountPaid;
                }

                var dueDate = DateOnly.TryParseExact(invoice.InvoiceDate, "yyyy-MM-dd",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                    ? date.AddDays(30).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                    : string.Empty;

                var overdue = (int?)null;
                var ageBand = status == "Settled" ? "Settled" : string.Empty;
                if (status == "Unpaid")
                {
                    if (DateOnly.TryParseExact(dueDate, "yyyy-MM-dd",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out var due))
                    {
                        var days = reportDate.DayNumber - due.DayNumber;
                        overdue = Math.Max(0, days);
                        ageBand = days < 0 ? "NotDue" : days <= 30 ? "0-30"
                            : days <= 60 ? "31-60" : days <= 90 ? "61-90" : "90+";
                    }
                    else
                    {
                        ageBand = "Unknown";
                    }
                }

                var descriptions = invoice.Items.OrderBy(i => i.RowOrder)
                    .Select(i => i.Description.Trim())
                    .Where(d => d.Length > 0).Distinct().Take(3).ToList();

                rows.Add(new CustomerReceivableInvoiceDto
                {
                    InvoiceId = invoice.Id,
                    InvoiceNumber = invoice.InvoiceNumber,
                    InvoiceDate = invoice.InvoiceDate,
                    DateDue = dueDate,
                    Description = descriptions.Count > 0 ? string.Join("; ", descriptions)
                        : invoice.AdditionalInformation.Trim(),
                    Currency = currency,
                    Status = status,
                    OriginalAmount = amount,
                    AmountPaid = paid ? payment!.AmountPaid : 0m,
                    AmountDue = status == "Unpaid" ? amount : 0m,
                    AgeBand = ageBand,
                    OverdueDays = overdue,
                    ReceiptId = paid ? payment!.ReceiptId : string.Empty,
                    ReceiptNumber = paid ? payment!.ReceiptNumber : string.Empty,
                    Reference = paid ? payment!.Reference : string.Empty,
                    PaymentMethod = paid ? payment!.PaymentMethod : string.Empty,
                    PaidOn = paid ? payment!.PaymentDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : string.Empty
                });
            }

            var summaries = rows
                .Where(row => row.Status != "NeedsReview")
                .GroupBy(row => row.Currency)
                .Select(group => new ReceivableCurrencySummaryDto
                {
                    Currency = group.Key,
                    TotalInvoiced = group.Sum(row => row.OriginalAmount),
                    TotalPaid = group.Sum(row => row.AmountPaid),
                    Outstanding = group.Sum(row => row.AmountDue),
                    NotDue = group.Where(row => row.AgeBand == "NotDue").Sum(row => row.AmountDue),
                    Days0To30 = group.Where(row => row.AgeBand == "0-30").Sum(row => row.AmountDue),
                    Days31To60 = group.Where(row => row.AgeBand == "31-60").Sum(row => row.AmountDue),
                    Days61To90 = group.Where(row => row.AgeBand == "61-90").Sum(row => row.AmountDue),
                    Over90Days = group.Where(row => row.AgeBand == "90+").Sum(row => row.AmountDue)
                })
                .OrderBy(summary => summary.Currency)
                .ToList();

            return Ok(new CustomerReceivablesDto
            {
                CustomerId = customer.Id,
                CustomerCode = customer.CustomerCode,
                CustomerName = customer.CustomerName,
                AsOfDate = reportDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                NeedsReviewCount = rows.Count(row => row.Status == "NeedsReview"),
                FullySettled = rows.Any(row => row.Status == "Settled") &&
                    rows.All(row => row.Status == "Settled" || row.Status == "NoAmountDue"),
                CurrencySummaries = summaries,
                Invoices = rows
            });
        }

        private static string GetStatus(TaxInvoice invoice, bool paid)
        {
            if (paid) return "Settled";
            if (!TryReadAmount(invoice, out _, out var amount)) return "NeedsReview";
            return amount == 0m ? "NoAmountDue" : "Unpaid";
        }

        private static bool MatchesCustomer(TaxInvoice invoice, Customer customer)
        {
            var registeredTin = customer.TinNumber?.Trim() ?? string.Empty;
            var invoiceTin = invoice.PurchaserTin?.Trim() ?? string.Empty;
            if (registeredTin.Length > 0 && invoiceTin.Length > 0)
                return string.Equals(registeredTin, invoiceTin, StringComparison.OrdinalIgnoreCase);
            return string.Equals(invoice.PurchaserName?.Trim(), customer.CustomerName?.Trim(),
                StringComparison.OrdinalIgnoreCase);
        }

        private static bool TryReadAmount(TaxInvoice invoice, out string currency, out decimal amount)
        {
            var lkr = invoice.TotalAmountIncludingVatLkr?.Trim() ?? string.Empty;
            currency = lkr.Length > 0 ? "LKR" : "USD";
            var raw = currency == "LKR" ? lkr
                : invoice.TotalAmountIncludingVat?.Trim() ?? string.Empty;
            var valid = decimal.TryParse(raw, NumberStyles.Number,
                CultureInfo.InvariantCulture, out amount);
            if (valid)
            {
                amount = decimal.Round(amount, 2, MidpointRounding.AwayFromZero);
                valid = amount >= 0m;
            }
            return valid;
        }
    }
}
