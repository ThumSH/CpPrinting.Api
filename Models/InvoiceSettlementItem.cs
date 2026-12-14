
using System.ComponentModel.DataAnnotations;

namespace CpPrinting.Api.Models
{
    public class InvoiceSettlementItem
    {
        [Key]
        public string Id { get; set; } =
            Guid.NewGuid().ToString();

        [Required]
        public string ReceiptId { get; set; } = string.Empty;

        public InvoiceSettlementReceipt? Receipt { get; set; }

        [Required]
        public string TaxInvoiceId { get; set; } = string.Empty;

        public TaxInvoice? TaxInvoice { get; set; }

        // Historical invoice number at the time of payment.
        public string InvoiceNumber { get; set; } = string.Empty;

        // Full payment amount, verified by the backend.
        public decimal AmountPaid { get; set; }
    }
}
