using System.Data;
using System.Globalization;
using System.Security.Claims;
using CpPrinting.Api.Data;
using CpPrinting.Api.DTOs;
using CpPrinting.Api.Models;
using CpPrinting.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace CpPrinting.Api.Controllers
{
    [ApiController]
    [Route("api/invoice-settlements")]
    [Authorize(Roles = "Admin,SuperAdmin,Accounts")]
    public class InvoiceSettlementsController : ControllerBase
    {
        private readonly AppDbContext _context;
        private readonly ActivityLogger _logger;

        public InvoiceSettlementsController(AppDbContext context, ActivityLogger logger)
        {
            _context = context;
            _logger = logger;
        }

        // GET /api/invoice-settlements/customers/{customerId}/outstanding
        [HttpGet("customers/{customerId}/outstanding")]
        public async Task<ActionResult<List<OutstandingInvoiceDto>>> GetOutstanding(string customerId)
        {
            var customer = await _context.Customers.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == customerId);
            if (customer == null)
                return NotFound("Customer not found.");

            var name = customer.CustomerName.Trim();
            var tin = customer.TinNumber.Trim();

            // Existing TaxInvoices have no CustomerId. Match registered customer
            // by TIN; only fall back to exact name for invoices without a TIN.
            var candidates = await _context.TaxInvoices.AsNoTracking()
                .Include(i => i.Items)
                .Where(i => i.PurchaserName == name ||
                    (tin != "" && i.PurchaserTin == tin))
                .OrderBy(i => i.InvoiceDate)
                .ToListAsync();

            var matches = candidates.Where(i => MatchesCustomer(i, customer)).ToList();
            var ids = matches.Select(i => i.Id).ToList();
            var paidIds = await _context.InvoiceSettlementItems.AsNoTracking()
                .Where(i => ids.Contains(i.TaxInvoiceId))
                .Select(i => i.TaxInvoiceId)
                .ToListAsync();
            var paid = paidIds.ToHashSet(StringComparer.Ordinal);

            var outstanding = new List<OutstandingInvoiceDto>();
            foreach (var invoice in matches.Where(i => !paid.Contains(i.Id)))
            {
                if (!TryReadAmount(invoice, out var currency, out var amount))
                    return Conflict($"Invoice {invoice.InvoiceNumber} has an invalid total. Correct it before settling invoices for this customer.");
                if (amount == 0m) continue; // No payment due; not marked paid.

                var dateDue = DateOnly.TryParseExact(invoice.InvoiceDate, "yyyy-MM-dd",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                    ? date.AddDays(30).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                    : string.Empty;

                var descriptions = invoice.Items.OrderBy(i => i.RowOrder)
                    .Select(i => i.Description.Trim())
                    .Where(s => s.Length > 0).Distinct().Take(3).ToList();
                var description = descriptions.Count > 0
                    ? string.Join("; ", descriptions)
                    : invoice.AdditionalInformation.Trim();

                outstanding.Add(new OutstandingInvoiceDto
                {
                    Id = invoice.Id,
                    InvoiceNumber = invoice.InvoiceNumber,
                    InvoiceDate = invoice.InvoiceDate,
                    DateDue = dateDue,
                    Description = description,
                    Currency = currency,
                    AmountDue = amount
                });
            }

            return Ok(outstanding);
        }

        // GET /api/invoice-settlements/customers/{customerId}/history
        [HttpGet("customers/{customerId}/history")]
        public async Task<ActionResult<List<InvoiceSettlementReceiptDto>>> GetHistory(string customerId)
        {
            if (!await _context.Customers.AsNoTracking().AnyAsync(c => c.Id == customerId))
                return NotFound("Customer not found.");

            var receipts = await _context.InvoiceSettlementReceipts.AsNoTracking()
                .Include(r => r.Items)
                .Where(r => r.CustomerId == customerId)
                .OrderByDescending(r => r.PaymentDate)
                .ThenByDescending(r => r.RecordedAt)
                .ToListAsync();

            return Ok(receipts.Select(ToDto).ToList());
        }

        // GET /api/invoice-settlements/{id}
        [HttpGet("{id}")]
        public async Task<ActionResult<InvoiceSettlementReceiptDto>> GetReceipt(string id)
        {
            var receipt = await _context.InvoiceSettlementReceipts.AsNoTracking()
                .Include(r => r.Items)
                .FirstOrDefaultAsync(r => r.Id == id);
            if (receipt == null)
                return NotFound("Settlement receipt not found.");
            return Ok(ToDto(receipt));
        }

        // POST /api/invoice-settlements
        // Full invoice payments only. Server gets amounts from saved invoices,
        // never from editable client-side amounts.
        [HttpPost]
        public async Task<ActionResult<InvoiceSettlementReceiptDto>> Create(
            [FromBody] CreateInvoiceSettlementRequestDto request)
        {
            if (string.IsNullOrWhiteSpace(request.CustomerId))
                return BadRequest("Select a customer.");
            if (request.PaymentDate == default)
                return BadRequest("Payment date is required.");

            var method = request.PaymentMethod?.Trim() ?? string.Empty;
            var allowedMethods = new[] { "Cash", "Cheque", "Credit Card", "Bank" };
            method = allowedMethods.FirstOrDefault(m =>
                string.Equals(m, method, StringComparison.OrdinalIgnoreCase)) ?? string.Empty;
            if (method == "")
                return BadRequest("Payment method must be Cash, Cheque, Credit Card, or Bank.");

            var currency = request.Currency?.Trim().ToUpperInvariant() ?? string.Empty;
            if (currency != "USD" && currency != "LKR")
                return BadRequest("Choose USD or LKR as the settlement currency.");

            var ids = request.InvoiceIds ?? new List<string>();
            if (ids.Count == 0 || ids.Count > 100 || ids.Any(string.IsNullOrWhiteSpace)
                || ids.Distinct(StringComparer.Ordinal).Count() != ids.Count)
                return BadRequest("Select between 1 and 100 distinct invoices.");

            // SERIALIZABLE + unique index on InvoiceSettlementItems.TaxInvoiceId
            // prevent two concurrent users settling the same invoice twice.
            await using var transaction = await _context.Database
                .BeginTransactionAsync(IsolationLevel.Serializable);
            try
            {
                var customer = await _context.Customers.AsNoTracking()
                    .FirstOrDefaultAsync(c => c.Id == request.CustomerId);
                if (customer == null)
                    return NotFound("Customer not found.");

                var invoices = await _context.TaxInvoices.AsNoTracking()
                    .Where(i => ids.Contains(i.Id))
                    .ToListAsync();
                if (invoices.Count != ids.Count)
                    return BadRequest("One or more selected invoices no longer exist.");

                if (invoices.Any(i => !MatchesCustomer(i, customer)))
                    return BadRequest("A selected invoice does not belong to this customer.");

                var alreadyPaid = await _context.InvoiceSettlementItems.AsNoTracking()
                    .AnyAsync(i => ids.Contains(i.TaxInvoiceId));
                if (alreadyPaid)
                    return Conflict("An invoice was already settled. Refresh outstanding invoices.");

                var items = new List<InvoiceSettlementItem>();
                foreach (var invoice in invoices)
                {
                    if (!TryReadAmount(invoice, out var invoiceCurrency, out var amount))
                        return Conflict($"Invoice {invoice.InvoiceNumber} has an invalid total.");
                    if (invoiceCurrency != currency)
                        return BadRequest($"Invoice {invoice.InvoiceNumber} is in {invoiceCurrency}. Use a separate receipt for each currency.");
                    if (amount <= 0m)
                        return BadRequest($"Invoice {invoice.InvoiceNumber} has no positive amount due.");

                    items.Add(new InvoiceSettlementItem
                    {
                        Id = Guid.NewGuid().ToString(),
                        TaxInvoiceId = invoice.Id,
                        InvoiceNumber = invoice.InvoiceNumber,
                        AmountPaid = amount
                    });
                }

                var username = User.Identity?.Name ?? "unknown";
                var operatorName = await GetVerifiedOperatorName(username);
                var receipt = new InvoiceSettlementReceipt
                {
                    Id = Guid.NewGuid().ToString(),
                    CustomerId = customer.Id,
                    Reference = request.Reference?.Trim() ?? string.Empty,
                    ReceiptNumber = request.ReceiptNumber?.Trim() ?? string.Empty,
                    PaymentDate = request.PaymentDate,
                    PaymentMethod = method,
                    Currency = currency,
                    RecordedBy = username,
                    OperatorName = operatorName,
                    RecordedAt = DateTime.UtcNow,
                    Items = items
                };

                foreach (var item in receipt.Items)
                    item.ReceiptId = receipt.Id;

                _context.InvoiceSettlementReceipts.Add(receipt);
                await _context.SaveChangesAsync();

                await _logger.Log(User, HttpContext,
                    "Create", "InvoiceSettlementReceipt", receipt.Id,
                    $"Settled {items.Count} invoice(s) for customer {customer.CustomerCode}; " +
                    $"amount {items.Sum(i => i.AmountPaid):0.00} {currency}");

                await transaction.CommitAsync();
                return CreatedAtAction(nameof(GetReceipt),
                    new { id = receipt.Id }, ToDto(receipt));
            }
            catch (DbUpdateException ex) when (
                ex.InnerException is SqlException sql &&
                (sql.Number == 2601 || sql.Number == 2627))
            {
                await transaction.RollbackAsync();
                return Conflict("An invoice was settled by another user. Refresh and try again.");
            }
        }

        private async Task<string> GetVerifiedOperatorName(string fallback)
        {
            var sessionId = Request.Headers["X-Session-Id"].FirstOrDefault();
            var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value
                ?? User.FindFirst("sub")?.Value;
            var role = User.FindFirst(ClaimTypes.Role)?.Value;
            if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(userId)
                || string.IsNullOrWhiteSpace(role))
                return fallback;

            var session = await _context.UserSessions.AsNoTracking()
                .FirstOrDefaultAsync(s => s.Id == sessionId && s.UserId == userId
                    && s.UserRole == role && s.IsActive);
            if (session == null) return fallback;

            var selected = await _context.UserSessionEvents.AsNoTracking()
                .AnyAsync(e => e.SessionId == sessionId && e.EventType == "OperatorSelected");
            return selected ? session.UserName : fallback;
        }

        private static bool MatchesCustomer(TaxInvoice invoice, Customer customer)
        {
            var registeredTin = customer.TinNumber?.Trim() ?? string.Empty;
            var invoiceTin = invoice.PurchaserTin?.Trim() ?? string.Empty;
            if (registeredTin.Length > 0 && invoiceTin.Length > 0)
                return string.Equals(registeredTin, invoiceTin,
                    StringComparison.OrdinalIgnoreCase);
            return string.Equals(invoice.PurchaserName?.Trim(), customer.CustomerName?.Trim(),
                StringComparison.OrdinalIgnoreCase);
        }

        // LKR is the settlement currency for invoices with a manually stored LKR total.
        // Otherwise the original USD total is used. NEVER add USD and LKR together.
        private static bool TryReadAmount(TaxInvoice invoice,
            out string currency, out decimal amount)
        {
            var lkr = invoice.TotalAmountIncludingVatLkr?.Trim() ?? "";
            currency = lkr.Length > 0 ? "LKR" : "USD";
            var raw = currency == "LKR"
                ? lkr : invoice.TotalAmountIncludingVat?.Trim() ?? "";
            var valid = decimal.TryParse(raw, NumberStyles.Number,
                CultureInfo.InvariantCulture, out amount);
            if (valid)
            {
                amount = decimal.Round(amount, 2, MidpointRounding.AwayFromZero);
                valid = amount >= 0m;
            }
            return valid;
        }

        private static InvoiceSettlementReceiptDto ToDto(InvoiceSettlementReceipt receipt) => new()
        {
            Id = receipt.Id,
            CustomerId = receipt.CustomerId,
            Reference = receipt.Reference,
            ReceiptNumber = receipt.ReceiptNumber,
            PaymentDate = receipt.PaymentDate,
            PaymentMethod = receipt.PaymentMethod,
            Currency = receipt.Currency,
            TotalPaid = receipt.Items.Sum(i => i.AmountPaid),
            RecordedBy = receipt.RecordedBy,
            OperatorName = receipt.OperatorName,
            RecordedAt = receipt.RecordedAt,
            Items = receipt.Items.Select(i => new InvoiceSettlementLineDto
            {
                InvoiceId = i.TaxInvoiceId,
                InvoiceNumber = i.InvoiceNumber,
                AmountPaid = i.AmountPaid
            }).ToList()
        };
    }
}
