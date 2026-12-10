using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace Etc.Shared.DTOs
{
    public class ReportRequest : IValidatableObject
    {
        public DateTime FromDate { get; set; }
        public DateTime ToDate { get; set; }

        // ডিফল্ট হিসেবে "Success" সেট করা হলো
        public string? ReportType { get; set; } = Etc.Shared.Constants.ReportType.Success;

        public string? TranMode { get; set; }
        public string? SourceChannel { get; set; }

        /// <summary>
        /// মডেল বাইন্ডিংয়ের সময় ক্রস-প্রপার্টি ভ্যালিডেশন (FromDate ও ToDate-এর তুলনা) সম্পন্ন করে।
        /// </summary>
        public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
        {
            if (FromDate == default)
            {
                yield return new ValidationResult(
                    "Valid FromDate is required.",
                    new[] { nameof(FromDate) }
                );
            }

            if (ToDate == default)
            {
                yield return new ValidationResult(
                    "Valid ToDate is required.",
                    new[] { nameof(ToDate) }
                );
            }

            // রিপোর্টে পুরো দিন (.Date) হিসাব করা হয়, তাই শুধু তারিখ অংশটুকু তুলনা করা হচ্ছে
            if (FromDate != default && ToDate != default && ToDate.Date < FromDate.Date)
            {
                yield return new ValidationResult(
                    "ToDate cannot be earlier than FromDate.",
                    new[] { nameof(ToDate) }
                );
            }
        }
    }

    public class ReportResponse
    {
        public ReportSummaryDto Summary { get; set; } = new();
        public List<ReportDetailDto> Details { get; set; } = new();
    }

    public class ReportSummaryDto
    {
        public int TotalTransactions { get; set; }
        public decimal TotalAmount { get; set; }
        public DateTime FromDate { get; set; }
        public DateTime ToDate { get; set; }
        public string FilteredTranMode { get; set; } = "ALL";
    }

    public class ReportDetailDto
    {
        public Guid Id { get; set; }
        public string BankTxnId { get; set; } = string.Empty;
        public DateTime BankTxnDate { get; set; }
        public string? SourceAccountNo { get; set; }
        public decimal TransactionAmount { get; set; }
        public string TranMode { get; set; } = string.Empty;
        public string TranStatus { get; set; } = string.Empty;
        public string SettlStatus { get; set; } = string.Empty;

        public string? RefTxnId { get; set; }

        // =====================================================================
        // Toll Debit Fields (Credit লেনদেনে null থাকলে JSON রেসপন্সে দেখাবে না)
        // =====================================================================
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? PartnerId { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? PartnerTxnId { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] 
        public string? RefNo1 { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? RefNo2 { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? RefNo3 { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? RefNo4 { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? RefNo5 { get; set; }



        // =====================================================================
        // Credit Fields (Debit লেনদেনে null থাকলে JSON রেসপন্সে দেখাবে না)
        // =====================================================================
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? WalletNo { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? SourceChannel { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public DateTime? ChannelTransactionDate { get; set; }
    }

    public class MasterBalanceSummaryResponse
    {
        public decimal OpeningBalance { get; set; }     // FromDate-এর পূর্ববর্তী মাস্টার ব্যালেন্স
        public decimal TotalTopUpAmount { get; set; }   // নির্ধারিত মেয়াদের প্রকৃত টপ-আপ (রিফান্ড বাদে)
        public decimal GrossTollAmount { get; set; }    // নির্ধারিত মেয়াদের মোট টোল কালেকশন চেষ্টা (Success + Reversed)
        public decimal ReversedTollAmount { get; set; } // নির্ধারিত মেয়াদের রিভার্সড টোল
        public decimal NetTollAmount { get; set; }      // GrossToll - ReversedToll
        public decimal ClosingBalance { get; set; }     // OpeningBalance + TotalTopUp - NetToll

        public DateTime? FromDate { get; set; }
        public DateTime ToDate { get; set; }
    }
}