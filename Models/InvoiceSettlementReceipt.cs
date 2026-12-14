
using System.ComponentModel.DataAnnotations;

namespace CpPrinting.Api.Models
{
    public class InvoiceSettlementReceipt
    {
        [Key]
        public string Id { get; set; } =
            Guid.NewGuid().ToString();

        [Required]
        public string CustomerId { get; set; } = string.Empty;

        public Customer? Customer { get; set; }

        public string Reference { get; set; } = string.Empty;
        public string ReceiptNumber { get; set; } = string.Empty;

        public DateOnly PaymentDate { get; set; }

        public string PaymentMethod { get; set; } = string.Empty;

        // USD or LKR. A single receipt uses one currency.
        public string Currency { get; set; } = "USD";

        public string RecordedBy { get; set; } = string.Empty;
        public string OperatorName { get; set; } = string.Empty;

        public DateTime RecordedAt { get; set; } = DateTime.UtcNow;

        public List<InvoiceSettlementItem> Items { get; set; }
            = new();
    }
}
