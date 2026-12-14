namespace CpPrinting.Api.DTOs
{
    public class InvoicePaymentStatusesRequestDto
    {
        public List<string> InvoiceIds { get; set; } = new();
    }

    public class InvoicePaymentStatusDto
    {
        public string InvoiceId { get; set; } = string.Empty;
        // Settled, Unpaid, NoAmountDue or NeedsReview
        public string Status { get; set; } = string.Empty;
    }

    public class CustomerReceivableInvoiceDto
    {
        public string InvoiceId { get; set; } = string.Empty;
        public string InvoiceNumber { get; set; } = string.Empty;
        public string InvoiceDate { get; set; } = string.Empty;
        public string DateDue { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string Currency { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public decimal OriginalAmount { get; set; }
        public decimal AmountPaid { get; set; }
        public decimal AmountDue { get; set; }
        public string AgeBand { get; set; } = string.Empty;
        public int? OverdueDays { get; set; }
        public string ReceiptId { get; set; } = string.Empty;
        public string ReceiptNumber { get; set; } = string.Empty;
        public string Reference { get; set; } = string.Empty;
        public string PaymentMethod { get; set; } = string.Empty;
        public string PaidOn { get; set; } = string.Empty;
    }

    public class ReceivableCurrencySummaryDto
    {
        public string Currency { get; set; } = string.Empty;
        public decimal TotalInvoiced { get; set; }
        public decimal TotalPaid { get; set; }
        public decimal Outstanding { get; set; }
        public decimal NotDue { get; set; }
        public decimal Days0To30 { get; set; }
        public decimal Days31To60 { get; set; }
        public decimal Days61To90 { get; set; }
        public decimal Over90Days { get; set; }
    }

    public class CustomerReceivablesDto
    {
        public string CustomerId { get; set; } = string.Empty;
        public string CustomerCode { get; set; } = string.Empty;
        public string CustomerName { get; set; } = string.Empty;
        public string AsOfDate { get; set; } = string.Empty;
        public bool FullySettled { get; set; }
        public int NeedsReviewCount { get; set; }
        public List<ReceivableCurrencySummaryDto> CurrencySummaries { get; set; } = new();
        public List<CustomerReceivableInvoiceDto> Invoices { get; set; } = new();
    }
}
