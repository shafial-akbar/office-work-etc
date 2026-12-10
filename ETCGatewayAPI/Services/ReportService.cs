using Etc.Shared.Interfaces;
using Etc.Shared.Models;
using Etc.Shared.DTOs;
using ETCGatewayAPI.Data;
using Microsoft.EntityFrameworkCore;
using Etc.Shared.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace ETCGatewayAPI.Services
{
    public class ReportService : IReportService
    {
        private readonly DatabaseContext _context;
        private readonly IHttpContextAccessor _httpContextAccessor;
        private readonly ILogger<ReportService> _logger;

        public ReportService(DatabaseContext context,
                             IHttpContextAccessor httpContextAccessor,
                             ILogger<ReportService> logger)
        {
            _context = context;
            _httpContextAccessor = httpContextAccessor;
            _logger = logger;
        }

        /// <summary>
        /// তারিখ, রিপোর্টের ধরন (ReportType), লেনদেনের মোড (Debit/Credit) এবং সোর্স চ্যানেল অনুযায়ী
        /// ট্রানজেকশন রিপোর্ট ও সারসংক্ষেপ (Summary) তৈরি করে।
        /// </summary>
        /// <remarks>
        /// ব্যবহারের উদাহরণ (API Request Payload):
        /// 
        /// উদাহরণ ১ (ডিফল্ট সাকসেস রিপোর্ট - ReportType না পাঠালেও "Success" ধরবে):
        /// {
        ///   "fromDate": "2026-12-08",
        ///   "toDate": "2026-12-08"
        /// }
        /// -> ফলাফল: ৮ ডিসেম্বরের রাত ১২:০০:০০ AM থেকে ১১:৫৯:৫৯ PM পর্যন্ত শুধুমাত্র সফল (Success) সব Debit ও Credit লেনদেন আসবে।
        ///
        /// উদাহরণ ২ (শুধুমাত্র টোল কর্তন / Debit রিপোর্ট):
        /// {
        ///   "fromDate": "2026-12-01",
        ///   "toDate": "2026-12-08",
        ///   "reportType": "Success",
        ///   "tranMode": "Debit"
        /// }
        /// -> ফলাফল: ১-৮ ডিসেম্বরের সফল টোল ডেবিট লেনদেন আসবে। রেসপন্সে PartnerId ও PartnerTxnId থাকবে, কিন্তু ChannelTransactionDate (null হওয়ায়) থাকবে না।
        ///
        /// উদাহরণ ৩ (ওয়ালেট টপ-আপ / Credit রিপোর্ট):
        /// {
        ///   "fromDate": "2026-12-01",
        ///   "toDate": "2026-12-08",
        ///   "reportType": "Success",
        ///   "tranMode": "Credit",
        ///   "sourceChannel": "W"
        /// }
        /// -> ফলাফল: শুধুমাত্র Wallet চ্যানেল ("W") দিয়ে আসা সফল টপ-আপ লেনদেন আসবে; টোল রিভার্সালের ইন-হাউস রিফান্ড ক্রেডিট (_REV) বাদ পড়বে।
        /// -> রেসপন্সে ChannelTransactionDate থাকবে, কিন্তু PartnerId ও PartnerTxnId (null হওয়ায়) থাকবে না।
        ///
        /// উদাহরণ ৪ (অডিট / রিকনসিলিয়েশনের জন্য Success + Reversed উভয় লেনদেন):
        /// {
        ///   "fromDate": "2026-12-08",
        ///   "toDate": "2026-12-08",
        ///   "reportType": "All"
        /// }
        /// -> ফলাফল: সফল (Success) এবং বাতিলকৃত (Reversed) উভয় লেনদেনই একসাথে আসবে।
        /// </remarks>
        /// <param name="request">রিপোর্ট ফিল্টারিং প্যারামিটারসমূহ</param>
        /// <returns>রিপোর্টের সারসংক্ষেপ (Summary) এবং বিস্তারিত তালিকা (Details)</returns>
        public async Task<ReportResponse> GetReportAsync(ReportRequest request)
        {
            try
            {
                // =========================================================================
                // ১. ইনডেক্স-বান্ধব Half-Open Date Interval তৈরি: [FromDate, ToDate + 1 Day)
                // =========================================================================
                // উদাহরণ: FromDate = "2026-12-08" এবং ToDate = "2026-12-08" পাঠানো হলে:
                // fromDate        = 2026-12-08 00:00:00
                // toDateExclusive = 2026-12-09 00:00:00
                // এতে ৮ ডিসেম্বরের প্রথম সেকেন্ড থেকে শেষ মিলিসেকেন্ড পর্যন্ত সব ডাটা কভার হয়
                // এবং PostgreSQL-এ BankTxnDate কলামের Index সরাসরি ব্যবহৃত হয়।
                var fromDate = request.FromDate.Date;
                var toDateExclusive = request.ToDate.Date.AddDays(1);

                // শুধুমাত্র ডাটা রিড করার জন্য AsNoTracking() ব্যবহার করা হয়েছে (EF Core Change Tracker বন্ধ থাকে, ফলে মেমোরি ও গতি সাশ্রয় হয়)
                var query = _context.DoTransactions.AsNoTracking();

                // =========================================================================
                // ২. BankTxnDate অনুযায়ী Date Range ফিল্টার প্রয়োগ
                // =========================================================================
                query = query.Where(t => t.BankTxnDate >= fromDate && t.BankTxnDate < toDateExclusive);

                // =========================================================================
                // ৩. ReportType অনুযায়ী স্ট্যাটাস ফিল্টারিং (Default: ReportType.Success)
                // =========================================================================
                // রিকোয়েস্টে ReportType null, ফাঁকা বা স্পেস থাকলে ডিফল্ট হিসেবে ReportType.Success ধরা হবে
                var effectiveReportType = string.IsNullOrWhiteSpace(request.ReportType)
                    ? ReportType.Success
                    : request.ReportType.Trim();

                query = effectiveReportType.ToLowerInvariant() switch
                {
                    // "Settled": শুধুমাত্র EOD সেটেলমেন্ট সম্পন্ন হওয়া (Settled) লেনদেন
                    var rt when rt == ReportType.Settled.ToLowerInvariant() =>
                        query.Where(t => t.SettlStatus == SettlementStatus.Settled),

                    // "All": অডিট ও রিকনসিলিয়েশনের জন্য সফল (Success) এবং বাতিল (Reversed) উভয় লেনদেন
                    var rt when rt == ReportType.All.ToLowerInvariant() =>
                        query.Where(t => t.TranStatus == TranStatus.Success || t.TranStatus == TranStatus.Reversed),

                    // "Reversed": শুধুমাত্র রিভার্স বা রিফান্ড হওয়া (Reversed) লেনদেন
                    var rt when rt == ReportType.Reversed.ToLowerInvariant() =>
                        query.Where(t => t.TranStatus == TranStatus.Reversed),

                    // "Success" (Default): শুধুমাত্র কার্যকর সফল (Success) লেনদেন
                    _ =>
                        query.Where(t => t.TranStatus == TranStatus.Success)
                };

                // =========================================================================
                // ৪. TranMode ফিল্টার (Debit অথবা Credit)
                // =========================================================================
                if (!string.IsNullOrWhiteSpace(request.TranMode))
                {
                    var filterTranMode = request.TranMode.Trim().ToLower();

                    // PostgreSQL-এ সঠিকভাবে SQL LOWER() ফাংশনে রূপান্তর হওয়ার জন্য ToLower() ব্যবহার করা হয়েছে
                    query = query.Where(t => t.TranMode.ToLower() == filterTranMode);

                    // বিজনেস লজিক: টোল রিভার্সাল (fn_reversetoll) হলে ওয়ালেটে টাকা ফেরত দেওয়ার জন্য একটি ইন-হাউস Credit এন্ট্রি তৈরি হয়,
                    // যার PartnerTxnId-এর শেষে "_REV" থাকে এবং OriginalBankTxnId পূরণ থাকে।
                    // সাধারণ Credit (Top-Up) রিপোর্ট চাওয়া হলে এই রিফান্ড এন্ট্রিগুলো বাদ থাকবে (যদি না ReportType = "Reversed" হয়)।
                    var isReversedReport = effectiveReportType.Equals(ReportType.Reversed, StringComparison.OrdinalIgnoreCase);

                    if (request.TranMode.Equals(TranMode.Credit, StringComparison.OrdinalIgnoreCase) && !isReversedReport)
                    {
                        query = query.Where(t => string.IsNullOrEmpty(t.OriginalBankTxnId) &&
                                                 (t.PartnerTxnId == null || !t.PartnerTxnId.EndsWith("_REV")));
                    }
                }

                // =========================================================================
                // ৫. SourceChannel ফিল্টার (যেমন: "W" = Wallet, "O" = SPG, "C" = Counter, "E" = Esheba)
                // =========================================================================
                if (!string.IsNullOrWhiteSpace(request.SourceChannel))
                {
                    var filterSourceChannel = request.SourceChannel.Trim().ToLower();

                    query = query.Where(t => t.SourceChannel != null && t.SourceChannel.ToLower() == filterSourceChannel);
                }

                // =========================================================================
                // ৬. সর্বশেষ লেনদেন আগে রেখে (Descending) DTO-তে ডাটা প্রোজেকশন
                // =========================================================================
                // শর্তসাপেক্ষে যেসব প্রপার্টিতে null সেট হচ্ছে, ReportDetailDto-তে [JsonIgnore(Condition = WhenWritingNull)]
                // থাকার কারণে JSON আউটপুটে ওই প্রপার্টিগুলো স্বয়ংক্রিয়ভাবে বাদ পড়বে।
                List<ReportDetailDto> details = await query
                    .OrderByDescending(t => t.BankTxnDate)
                    .Select(t => new ReportDetailDto
                    {
                        Id = t.Id,
                        BankTxnId = t.BankTxnId,
                        BankTxnDate = t.BankTxnDate,
                        SourceAccountNo = t.SourceAccountNo,
                        TransactionAmount = t.TransactionAmount,
                        TranMode = t.TranMode,
                        TranStatus = t.TranStatus,
                        SettlStatus = t.SettlStatus,

                        RefTxnId = t.TranMode == TranMode.Debit ? t.PartnerTxnId : t.RefNo1,

                        // Credit Fields: শুধুমাত্র Credit হলে t.PartnerId-এর মানটি WalletNo নামে দেখাবে
                        WalletNo = t.TranMode == TranMode.Credit ? t.PartnerId : null,
                        SourceChannel = t.TranMode == TranMode.Credit ? t.SourceChannel : null,
                        ChannelTransactionDate = t.TranMode == TranMode.Credit ? t.ChannelTransactionDate : null,

                        // Toll Debit Fields: শুধুমাত্র Debit হলে দেখাবে, Credit হলে null থাকবে (JSON-এ আসবে না)
                        PartnerId = t.TranMode == TranMode.Debit ? t.PartnerId : null,
                        PartnerTxnId = t.TranMode == TranMode.Debit ? t.PartnerTxnId : null,
                        RefNo1 = t.TranMode == TranMode.Debit ? t.RefNo1 : null,
                        RefNo2 = t.TranMode == TranMode.Debit ? t.RefNo2 : null,
                        RefNo3 = t.TranMode == TranMode.Debit ? t.RefNo3 : null,
                        RefNo4 = t.TranMode == TranMode.Debit ? t.RefNo4 : null,
                        RefNo5 = t.TranMode == TranMode.Debit ? t.RefNo5 : null
                    })
                    .ToListAsync();

                // =========================================================================
                // ৭. প্রাপ্ত ফলাফলের ওপর ভিত্তি করে রিপোর্টের সারসংক্ষেপ (Summary) তৈরি
                // =========================================================================
                var summary = new ReportSummaryDto
                {
                    TotalTransactions = details.Count,
                    TotalAmount = details.Sum(d => d.TransactionAmount),
                    FromDate = request.FromDate,
                    ToDate = request.ToDate,
                    FilteredTranMode = !string.IsNullOrWhiteSpace(request.TranMode) ? request.TranMode.Trim().ToUpper() : "ALL"
                };

                // =========================================================================
                // ৮. চূড়ান্ত রিপোর্ট রেসপন্স রিটার্ন
                // =========================================================================
                return new ReportResponse
                {
                    Summary = summary,
                    Details = details
                };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error generating report for Date Range: {FromDate} to {ToDate}, ReportType: {ReportType}",
                    request.FromDate, request.ToDate, request.ReportType);
                throw;
            }
        }
        public async Task<MasterBalanceSummaryResponse> GetMasterBalanceSummaryAsync(DateTime? fromDate, DateTime? toDate, DateTime? asOfDate = null)
        {
            try
            {
                // ১. তারিখ রেঞ্জ নির্ধারণ
                DateTime effectiveToDate = (toDate ?? asOfDate ?? DateTimeHelper.BdNow).Date;
                DateTime toDateExclusive = effectiveToDate.AddDays(1);
                DateTime? effectiveFromDate = fromDate?.Date;

                decimal openingBalance = 0m;

                // ২. Opening Balance গণনা (FromDate-এর পূর্ববর্তী সময়ের ব্যালেন্স)
                if (effectiveFromDate.HasValue)
                {
                    DateTime fromBoundary = effectiveFromDate.Value;

                    var openingSummary = await _context.DoTransactions
                        .Where(t => t.BankTxnDate < fromBoundary)
                        .GroupBy(t => 1)
                        .Select(g => new
                        {
                            // প্রকৃত টপ-আপ (রিফান্ড ক্রেডিট বাদ দিয়ে)
                            TopUp = g.Sum(x => x.TranMode.Equals(TranMode.Credit, StringComparison.OrdinalIgnoreCase)
                                            && x.TranStatus == TranStatus.Success
                                            && string.IsNullOrEmpty(x.OriginalBankTxnId)
                                            && (x.PartnerTxnId == null || !x.PartnerTxnId.EndsWith("_REV")) ? x.TransactionAmount : 0m),

                            // মোট টোল কালেকশন চেষ্টা (Success + Reversed)
                            GrossToll = g.Sum(x => x.TranMode.Equals(TranMode.Debit, StringComparison.OrdinalIgnoreCase)
                                                && (x.TranStatus == TranStatus.Success || x.TranStatus == TranStatus.Reversed) ? x.TransactionAmount : 0m),

                            // বাতিল হওয়া টোল
                            ReversedToll = g.Sum(x => x.TranMode.Equals(TranMode.Debit, StringComparison.OrdinalIgnoreCase)
                                                   && x.TranStatus == TranStatus.Reversed ? x.TransactionAmount : 0m)
                        })
                        .FirstOrDefaultAsync();

                    if (openingSummary != null)
                    {
                        decimal openingNetToll = openingSummary.GrossToll - openingSummary.ReversedToll;
                        openingBalance = openingSummary.TopUp - openingNetToll;
                    }
                }

                // ৩. নির্ধারিত সময়ের (Period) ডেটা গণনা
                var periodQuery = _context.DoTransactions.AsQueryable();

                if (effectiveFromDate.HasValue)
                {
                    periodQuery = periodQuery.Where(t => t.BankTxnDate >= effectiveFromDate.Value && t.BankTxnDate < toDateExclusive);
                }
                else
                {
                    periodQuery = periodQuery.Where(t => t.BankTxnDate < toDateExclusive);
                }

                var periodSummary = await periodQuery
                    .GroupBy(t => 1)
                    .Select(g => new
                    {
                        // প্রকৃত টপ-আপ (রিফান্ড ক্রেডিট বাদ)
                        TotalTopUp = g.Sum(x => x.TranMode.Equals(TranMode.Credit, StringComparison.OrdinalIgnoreCase)
                                             && x.TranStatus == TranStatus.Success
                                             && string.IsNullOrEmpty(x.OriginalBankTxnId)
                                             && (x.PartnerTxnId == null || !x.PartnerTxnId.EndsWith("_REV")) ? x.TransactionAmount : 0m),

                        // গ্রস টোল (Success + Reversed)
                        GrossToll = g.Sum(x => x.TranMode.Equals(TranMode.Debit, StringComparison.OrdinalIgnoreCase)
                                             && (x.TranStatus == TranStatus.Success || x.TranStatus == TranStatus.Reversed) ? x.TransactionAmount : 0m),

                        // রিভার্সড টোল
                        ReversedToll = g.Sum(x => x.TranMode.Equals(TranMode.Debit, StringComparison.OrdinalIgnoreCase)
                                                && x.TranStatus == TranStatus.Reversed ? x.TransactionAmount : 0m)
                    })
                    .FirstOrDefaultAsync();

                decimal periodTopUp = periodSummary?.TotalTopUp ?? 0m;
                decimal periodGrossToll = periodSummary?.GrossToll ?? 0m;
                decimal periodReversedToll = periodSummary?.ReversedToll ?? 0m;

                // ৪. নিখুঁত গাণিতিক সমীকরণ
                decimal periodNetToll = periodGrossToll - periodReversedToll;
                decimal closingBalance = openingBalance + periodTopUp - periodNetToll;

                return new MasterBalanceSummaryResponse
                {
                    OpeningBalance = openingBalance,
                    TotalTopUpAmount = periodTopUp,
                    GrossTollAmount = periodGrossToll,
                    ReversedTollAmount = periodReversedToll,
                    NetTollAmount = periodNetToll,
                    ClosingBalance = closingBalance,
                    FromDate = effectiveFromDate,
                    ToDate = effectiveToDate
                };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error occurred while generating Master Balance Summary Report.");
                throw;
            }
        }
    }
}