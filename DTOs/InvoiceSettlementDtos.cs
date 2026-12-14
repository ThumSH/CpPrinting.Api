namespace CpPrinting.Api.DTOs
{
    public class CreateInvoiceSettlementRequestDto
    {
        public string CustomerId { get; set; } = string.Empty;
        public string Reference { get; set; } = string.Empty;
        public string ReceiptNumber { get; set; } = string.Empty;
        public DateOnly PaymentDate { get; set; }
        public string PaymentMethod { get; set; } = string.Empty;
        public string Currency { get; set; } = string.Empty;
        public List<string> InvoiceIds { get; set; } = new();
    }

    public class OutstandingInvoiceDto
    {
        public string Id { get; set; } = string.Empty;
        public string InvoiceNumber { get; set; } = string.Empty;
        public string InvoiceDate { get; set; } = string.Empty;
        public string DateDue { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string Currency { get; set; } = string.Empty;
        public decimal AmountDue { get; set; }
    }

    public class InvoiceSettlementLineDto
    {
        public string InvoiceId { get; set; } = string.Empty;
        public string InvoiceNumber { get; set; } = string.Empty;
        public decimal AmountPaid { get; set; }
    }

    public class InvoiceSettlementReceiptDto
    {
        public string Id { get; set; } = string.Empty;
        public string CustomerId { get; set; } = string.Empty;
        public string Reference { get; set; } = string.Empty;
        public string ReceiptNumber { get; set; } = string.Empty;
        public DateOnly PaymentDate { get; set; }
        public string PaymentMethod { get; set; } = string.Empty;
        public string Currency { get; set; } = string.Empty;
        public decimal TotalPaid { get; set; }
        public string RecordedBy { get; set; } = string.Empty;
        public string OperatorName { get; set; } = string.Empty;
        public DateTime RecordedAt { get; set; }
        public List<InvoiceSettlementLineDto> Items { get; set; } = new();
    }
}
