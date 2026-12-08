using Etc.Shared.Interfaces;
using Etc.Shared.Models;
using Etc.Shared.DTOs;
using Etc.Shared.Helpers;
using ETCGatewayAPI.Data;
using Microsoft.EntityFrameworkCore;
using Etc.Shared.Constants;
using System.Text.Json;

namespace ETCGatewayAPI.Services
{
    public class WalletTransactionService : IWalletTransactionService
    {

        // ১. প্রতিটি ফিল্ড শুধুমাত্র একবারই থাকবে
        private readonly DatabaseContext _context;
        private readonly IHttpContextAccessor _httpContextAccessor;
        private readonly IServiceProvider _serviceProvider;
        private readonly ILogger<WalletTransactionService> _logger;


        // ২. কনস্ট্রাক্টর ইনিশিয়ালাইজেশন
        public WalletTransactionService(
            DatabaseContext context,
            IHttpContextAccessor httpContextAccessor, 
            IServiceProvider serviceProvider,
            ILogger<WalletTransactionService> logger)
        {
            _context = context;
            _httpContextAccessor = httpContextAccessor;
            _serviceProvider = serviceProvider;
            _logger = logger;
        }

        // ১. ওয়ালেট টপ-আপ (Wallet Credit)
        public async Task<TopUpResponse> TopUpWalletAsync(TopUpRequest request)
        {
            using var dbTransaction = await _context.Database.BeginTransactionAsync();
            var requestTime = DateTimeHelper.BdNow;

            try
            {
                // ১.১ ওয়ালেট ভ্যালিডেশন
                var wallet = await _context.Wallets
                    .FirstOrDefaultAsync(w => w.WalletNo == request.WalletNo && w.Status == WalletStatus.Active);

                if (wallet == null)
                {
                    _logger.LogWarning("TopUp Failed: Active wallet not found for WalletNo: {WalletNo}", request.WalletNo);

                    var notFoundResponse = new TopUpResponse
                    {
                        HttpCode = 404,
                        HttpStatus = "Not Found",
                        Message = "Active wallet record not found for the provided WalletNo."
                    };

                    await SaveTransactionLogAsync(
                        topUpRequest: request,
                        topUpResponse: notFoundResponse,
                        requestTime: requestTime,
                        status: "Failed",
                        requestType: TranLogRequestType.TopUp,
                        tranMode: TranMode.Credit,
                        errorMessage: notFoundResponse.Message
                    );

                    // 👈 Log সংরক্ষণের জন্য ট্রানজেকশন কমিক
                    await dbTransaction.CommitAsync();
                    return notFoundResponse;
                }

                // ১.২ RefNo1 Duplicacy Check
                bool isDuplicateRef = await _context.DoTransactions.AnyAsync(t => t.RefNo1 == request.ReferenceId);

                if (isDuplicateRef)
                {
                    _logger.LogWarning("TopUp Failed: Duplicate ReferenceId: {ReferenceId}", request.ReferenceId);

                    var duplicateResponse = new TopUpResponse
                    {
                        HttpCode = 400,
                        HttpStatus = "Bad Request",
                        Message = "The provided ReferenceId already exists."
                    };

                    await SaveTransactionLogAsync(
                        topUpRequest: request,
                        topUpResponse: duplicateResponse,
                        requestTime: requestTime,
                        status: "Failed",
                        requestType: TranLogRequestType.TopUp,
                        tranMode: TranMode.Credit,
                        errorMessage: "Duplicate ReferenceId"
                    );

                    // 👈 Log সংরক্ষণের জন্য ট্রানজেকশন কমিক
                    await dbTransaction.CommitAsync();
                    return duplicateResponse;
                }

                // ১.৩ Topup todayCount
                var todayCount = await _context.DoTransactions.CountAsync(t => t.WalletId == wallet.Id
                    && t.BankTxnDate.Date == DateTimeHelper.BdNow.Date
                    && t.TranStatus == TranStatus.Success);

                if (todayCount >= TopUpLimits.MaxDailyTopUpCount)
                {
                    _logger.LogWarning("TopUp Failed: Daily limit reached for WalletNo: {WalletNo}", request.WalletNo);

                    var limitResponse = new TopUpResponse
                    {
                        HttpCode = 400,
                        HttpStatus = "Bad Request",
                        Message = $"Daily top-up limit reached. Maximum allowed count is {TopUpLimits.MaxDailyTopUpCount} per day."
                    };

                    // 👈 লিমিট অতিক্রমের জন্য লগ সেভ ও কমিক
                    await SaveTransactionLogAsync(
                        topUpRequest: request,
                        topUpResponse: limitResponse,
                        requestTime: requestTime,
                        status: "Failed",
                        requestType: TranLogRequestType.TopUp,
                        tranMode: TranMode.Credit,
                        errorMessage: limitResponse.Message
                    );

                    await dbTransaction.CommitAsync();
                    return limitResponse;
                }

                // অডিটের জন্য ট্রানজেকশনের আগের ব্যালেন্স সংরক্ষণ
                decimal balanceBefore = wallet.Balance;

                // ২. ট্রানজেকশন এন্ট্রি তৈরি
                var transaction = new DoTransaction
                {
                    Id = Guid.NewGuid(),
                    WalletId = wallet.Id,
                    PartnerId = request.WalletNo,
                    SourceAccountNo = request.SourceAccountNo,
                    TransactionAmount = request.TransactionAmount,
                    RefNo1 = request.ReferenceId,
                    ChannelTransactionDate = DateTimeHelper.ParseToDateTime(request.ChannelTransactionDate),
                    TranMode = TranMode.Credit,
                    SourceChannel = request.SourceChannel,
                    BankTxnId = $"{DateTimeHelper.BdNow:yyMMddHHmmss}{Random.Shared.Next(100000, 999999)}",
                    BankTxnDate = DateTimeHelper.BdNow,
                    TranStatus = TranStatus.Success,
                    SettlStatus = SettlementStatus.Pending,
                    ResponseCode = "200",
                    ResponseMessage = "Success"
                };

                await _context.DoTransactions.AddAsync(transaction);

                // ৩. ওয়ালেট ব্যালেন্স আপডেট
                wallet.Balance += request.TransactionAmount;
                wallet.UpdatedAt = DateTimeHelper.BdNow;

                decimal balanceAfter = wallet.Balance;

                // ৪. সফল রেসপন্স অবজেক্ট তৈরি
                var successResponse = new TopUpResponse
                {
                    HttpCode = 200,
                    HttpStatus = "OK",
                    Message = "Transaction processed and wallet TopUp successfully.",
                    Body = new TopUpResultBody
                    {
                        BankTxnId = transaction.BankTxnId,
                        WalletNo = wallet.WalletNo,
                        NewBalance = wallet.Balance,
                        TransactionAmount = transaction.TransactionAmount,
                        TranStatus = transaction.TranStatus,
                        MobileNo = wallet.MobileNo,
                    }
                };

                // ৫. SaveTransactionLogAsync কল করা
                await SaveTransactionLogAsync(
                    topUpRequest: request,
                    topUpResponse: successResponse,
                    requestTime: requestTime,
                    status: "Success",
                    requestType: TranLogRequestType.TopUp,
                    tranMode: TranMode.Credit,
                    sblTxnId: transaction.BankTxnId,
                    balanceBefore: balanceBefore,
                    balanceAfter: balanceAfter
                );

                // ৬. ট্রানজেকশন কমিক
                await dbTransaction.CommitAsync();

                await _context.Entry(transaction).ReloadAsync();

                _logger.LogInformation("TopUp successful. BankTxnId: {BankTxnId}, RefId: {RefNo1}, New Balance: {Balance}", transaction.BankTxnId, transaction.RefNo1, wallet.Balance);

                return successResponse;
            }
            catch (Exception ex)
            {
                await dbTransaction.RollbackAsync();
                _logger.LogError(ex, "Error occurred during TopUpWallet for WalletNo: {WalletNo}, RefId: {RefNo1}", request.WalletNo, request.ReferenceId);

                var errorResponse = new TopUpResponse
                {
                    HttpCode = 500,
                    HttpStatus = "Internal Server Error",
                    Message = "An error occurred while processing the wallet TopUp transaction."
                };

                // 👈 রোলব্যাক হবার পর আলাদাভাবে ফেল্ড লগ সেভ নিশ্চিত করা
                await SaveTransactionLogAsync(
                    topUpRequest: request,
                    topUpResponse: errorResponse,
                    requestTime: requestTime,
                    status: "Failed",
                    requestType: TranLogRequestType.TopUp,
                    tranMode: TranMode.Credit,
                    errorMessage: ex.Message
                );

                return errorResponse;
            }
        }

        // ২. টোল কালেকশন ও ব্যালেন্স কাটা, Reversal

        #region "using Stored procedure"
        public async Task<DoTransactionResponse> DeductTollSpAsync(DoTransactionRequest request)
        {
            var requestTime = DateTime.Now;
            var bankTxnDate = DateTime.Now; // Log ও DoTransactions টেবিলের সময় সিঙ্ক রাখার জন্য
            string generatedBankTxnId = $"{bankTxnDate:yyMMddHHmmss}{Random.Shared.Next(100000, 999999)}";
            DateTime parsedPartnerDate = DateTimeHelper.ParseToDateTime(request.PartnerTransactionDate);

            try
            {
                // ১. Stored Procedure
                var spResult = await _context.Database
                    .SqlQueryRaw<SpDeductTollResult>(
                        @"SELECT * FROM fn_DeductToll({0}, {1}, {2}, {3}, {4}, {5}, {6}, {7}, {8}, {9}, {10}, {11})",
                        request.PartnerId ?? "",
                        request.PartnerTxnId ?? "",
                        parsedPartnerDate,
                        request.SourceAccountNo ?? "",
                        request.TransactionAmount,
                        request.RefNo1 ?? "",
                        request.RefNo2 ?? "",
                        request.RefNo3 ?? "",
                        request.RefNo4 ?? "",
                        request.RefNo5 ?? "",
                        generatedBankTxnId,
                        bankTxnDate
                    )
                    .ToListAsync();

                var result = spResult.FirstOrDefault();

                if (result == null || result.http_code != 200)
                {
                    int statusCode = result?.http_code ?? 500;
                    string statusMsg = result?.status_message ?? "Transaction processing failed.";

                    _logger.LogWarning("Deduction Failed for PartnerTxnId: {PartnerTxnId}. Code: {Code}, Message: {Message}",
                        request.PartnerTxnId, statusCode, statusMsg);

                    var failedResponse = new DoTransactionResponse
                    {
                        HttpCode = statusCode,
                        HttpStatus = statusCode == 404 ? "Not Found" : "Bad Request",
                        Message = statusMsg
                    };

                    // Non-blocking Audit Logging
                    _ = Task.Run(async () =>
                    {
                        using var scope = _serviceProvider.CreateScope();
                        var scopedContext = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
                        await SaveTransactionLogAsync(
                            request: request,
                            response: failedResponse,
                            requestTime: requestTime,
                            status: "Failed",
                            requestType: TranLogRequestType.TollDeduction,
                            tranMode: TranMode.Debit,
                            sblTxnId: "",
                            balanceBefore: result?.balance_before,
                            balanceAfter: result?.balance_after,
                            errorMessage: statusMsg,
                            dbContext: scopedContext
                        );
                    });

                    return failedResponse;
                }

                // ২. সফল রেসপন্স অবজেক্ট তৈরি
                var successResponse = new DoTransactionResponse
                {
                    HttpCode = 200,
                    HttpStatus = "OK",
                    Message = result.status_message,
                    Body = new TransactionResultBody
                    {
                        BankTxnId = result.bank_txn_id,
                        PartnerTxnId = request.PartnerTxnId,
                        TranStatus = TranStatus.Success,
                        TransactionAmount = request.TransactionAmount
                    }
                };

                // Non-blocking Audit Logging
                _ = Task.Run(async () =>
                {
                    using var scope = _serviceProvider.CreateScope();
                    var scopedContext = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
                    await SaveTransactionLogAsync(
                        dbContext: scopedContext,
                        request: request,
                        response: successResponse,
                        requestTime: requestTime,
                        status: "Success",
                        requestType: TranLogRequestType.TollDeduction,
                        tranMode: TranMode.Debit,
                        sblTxnId: result.bank_txn_id,
                        balanceBefore: result.balance_before,
                        balanceAfter: result.balance_after
                    );
                });

                _logger.LogInformation("Toll Deduction successful. BankTxnId: {BankTxnId}", result.bank_txn_id);

                return successResponse;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error occurred during DeductToll for PartnerTxnId: {PartnerTxnId}", request.PartnerTxnId);

                var errorResponse = new DoTransactionResponse
                {
                    HttpCode = 500,
                    HttpStatus = "Internal Server Error",
                    Message = "An error occurred while deducting toll amount."
                };

                // Non-blocking Exception Logging
                _ = Task.Run(async () =>
                {
                    using var scope = _serviceProvider.CreateScope();
                    var scopedContext = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
                    await SaveTransactionLogAsync(
                        dbContext: scopedContext,
                        request: request,
                        response: errorResponse,
                        requestTime: requestTime,
                        status: "Failed",
                        requestType: TranLogRequestType.TollDeduction,
                        tranMode: TranMode.Debit,
                        sblTxnId: "",
                        errorMessage: ex.Message
                    );
                });

                return errorResponse;
            }
        }
        public async Task<DoTransactionResponse> ReverseTollSpAsync(ReverseTransactionRequest request)
        {
            var requestTime = DateTime.Now;
            var bankTxnDate = DateTime.Now; // লগ ও DoTransactions টেবিলের সময় সিঙ্ক রাখার জন্য
            string generatedReversalBankTxnId = $"{bankTxnDate:yyMMddHHmmss}{Random.Shared.Next(100000, 999999)}_REV";

            try
            {
                // ১. PostgreSQL Stored Function কল
                var spResult = await _context.Database
                    .SqlQueryRaw<SpReverseTollResult>(
                        @"SELECT * FROM fn_reversetoll({0}, {1}, {2}, {3}, {4})",
                        request.PartnerId ?? "",
                        request.PartnerTxnId ?? "",
                        request.TransactionAmount,
                        generatedReversalBankTxnId,
                        bankTxnDate
                    )
                    .ToListAsync();

                var result = spResult.FirstOrDefault();

                // ২. রিভার্সাল ব্যর্থ হলে (HttpCode != 200)
                if (result == null || result.http_code != 200)
                {
                    int statusCode = result?.http_code ?? 500;
                    string statusMsg = result?.status_message ?? "Reversal processing failed.";

                    _logger.LogWarning("Reversal Failed for PartnerTxnId: {PartnerTxnId}. Code: {Code}, Message: {Message}",
                        request.PartnerTxnId, statusCode, statusMsg);

                    var failedResponse = new DoTransactionResponse
                    {
                        HttpCode = statusCode,
                        HttpStatus = statusCode switch
                        {
                            404 => "Not Found",
                            409 => "Conflict",
                            400 => "Bad Request",
                            _ => "Internal Server Error"
                        },
                        Message = statusMsg
                    };

                    // Non-blocking Audit Logging (ফেল্ড রিকোয়েস্ট লগ)
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            using var scope = _serviceProvider.CreateScope();
                            var scopedContext = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
                            await SaveTransactionLogAsync(
                                dbContext: scopedContext,
                                reverseRequest: request,
                                response: failedResponse,
                                requestTime: requestTime,
                                status: "Failed",
                                requestType: TranLogRequestType.TollReverse,
                                tranMode: TranMode.Credit,
                                sblTxnId: "",
                                balanceBefore: result?.balance_before,
                                balanceAfter: result?.balance_after,
                                errorMessage: statusMsg
                            );
                        }
                        catch (Exception logEx)
                        {
                            _logger.LogError(logEx, "Background logging failed for failed reversal of PartnerTxnId: {PartnerTxnId}", request.PartnerTxnId);
                        }
                    });

                    return failedResponse;
                }

                // ৩. সফল রেসপন্স অবজেক্ট তৈরি
                var successResponse = new DoTransactionResponse
                {
                    HttpCode = 200,
                    HttpStatus = "OK",
                    Message = result.status_message,
                    Body = new TransactionResultBody
                    {
                        BankTxnId = result.bank_txn_id,
                        PartnerTxnId = request.PartnerTxnId,
                        TranStatus = TranStatus.Success,
                        TransactionAmount = request.TransactionAmount
                    }
                };

                // Non-blocking Audit Logging (সফল ট্রানজেকশন লগ)
                _ = Task.Run(async () =>
                {
                    try
                    {
                        using var scope = _serviceProvider.CreateScope();
                        var scopedContext = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
                        await SaveTransactionLogAsync(
                            dbContext: scopedContext,
                            reverseRequest: request,
                            response: successResponse,
                            requestTime: requestTime,
                            status: "Success",
                            requestType: TranLogRequestType.TollReverse,
                            tranMode: TranMode.Credit,
                            sblTxnId: result.bank_txn_id,
                            balanceBefore: result.balance_before,
                            balanceAfter: result.balance_after
                        );
                    }
                    catch (Exception logEx)
                    {
                        _logger.LogError(logEx, "Background logging failed for successful reversal of PartnerTxnId: {PartnerTxnId}", request.PartnerTxnId);
                    }
                });

                _logger.LogInformation("Toll Reversal successful. Reversal BankTxnId: {BankTxnId}, PartnerTxnId: {PartnerTxnId}",
                    result.bank_txn_id, request.PartnerTxnId);

                return successResponse;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error occurred during ReverseToll for PartnerTxnId: {PartnerTxnId}", request.PartnerTxnId);

                var errorResponse = new DoTransactionResponse
                {
                    HttpCode = 500,
                    HttpStatus = "Internal Server Error",
                    Message = "An error occurred while processing the transaction reversal."
                };

                // Non-blocking Audit Logging (এক্সেপশন লগ)
                _ = Task.Run(async () =>
                {
                    try
                    {
                        using var scope = _serviceProvider.CreateScope();
                        var scopedContext = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
                        await SaveTransactionLogAsync(
                            dbContext: scopedContext,
                            reverseRequest: request,
                            response: errorResponse,
                            requestTime: requestTime,
                            status: "Failed",
                            requestType: TranLogRequestType.TollReverse,
                            tranMode: TranMode.Credit,
                            sblTxnId: "",
                            errorMessage: ex.Message
                        );
                    }
                    catch (Exception logEx)
                    {
                        _logger.LogError(logEx, "Background logging failed for reversal exception of PartnerTxnId: {PartnerTxnId}", request.PartnerTxnId);
                    }
                });

                return errorResponse;
            }
        }
        #endregion

        #region "Using ASP code"
        public async Task<DoTransactionResponse> DeductTollAsync(DoTransactionRequest request)
        {
            using var dbTransaction = await _context.Database.BeginTransactionAsync();
            var requestTime = DateTimeHelper.BdNow;

            try
            {
                // ১. ওয়ালেট ভ্যালিডেশন
                var wallet = await _context.Wallets
                    .FirstOrDefaultAsync(w => w.WalletNo == request.PartnerId && w.Status == WalletStatus.Active);

                if (wallet == null)
                {
                    _logger.LogWarning("Deduction Failed: Active wallet not found for PartnerId: {PartnerId}", request.PartnerId);

                    var notFoundResponse = new DoTransactionResponse
                    {
                        HttpCode = 404,
                        HttpStatus = "Not Found",
                        Message = "Active wallet not found."
                    };

                    await SaveTransactionLogAsync(
                        request: request,
                        response: notFoundResponse,
                        requestTime: requestTime,
                        status: "Failed",
                        requestType: TranLogRequestType.TollDeduction,
                        tranMode: TranMode.Debit,
                        sblTxnId: "",
                        errorMessage: notFoundResponse.Message
                    );

                    // 👈 Log সেভ রাখতে ট্রানজেকশন কমিক করা হলো
                    await dbTransaction.CommitAsync();
                    return notFoundResponse;
                }

                // অডিটের জন্য ট্রানজেকশনের আগের ব্যালেন্স সংরক্ষণ
                decimal balanceBefore = wallet.Balance;

                // পর্যাপ্ত ব্যালেন্স আছে কিনা চেক
                if (wallet.Balance < request.TransactionAmount)
                {
                    _logger.LogWarning("Deduction Failed: Insufficient balance for WalletNo: {PartnerId}. Current: {Balance}, Required: {Amount}",
                        request.PartnerId, wallet.Balance, request.TransactionAmount);

                    var insufficientBalanceResponse = new DoTransactionResponse
                    {
                        HttpCode = 400,
                        HttpStatus = "Bad Request",
                        Message = "Insufficient balance in wallet."
                    };

                    await SaveTransactionLogAsync(
                        request: request,
                        response: insufficientBalanceResponse,
                        requestTime: requestTime,
                        status: "Failed",
                        requestType: TranLogRequestType.TollDeduction,
                        tranMode: TranMode.Debit,
                        sblTxnId: "",
                        balanceBefore: balanceBefore,
                        balanceAfter: balanceBefore,
                        errorMessage: insufficientBalanceResponse.Message
                    );

                    // 👈 Log সেভ রাখতে ট্রানজেকশন কমিক করা হলো
                    await dbTransaction.CommitAsync();
                    return insufficientBalanceResponse;
                }

                // ২. ট্রানজেকশন এন্ট্রি তৈরি
                var transaction = new DoTransaction
                {
                    Id = Guid.NewGuid(),
                    WalletId = wallet.Id,
                    PartnerId = request.PartnerId,
                    PartnerTxnId = request.PartnerTxnId,
                    PartnerTransactionDate = DateTimeHelper.ParseToDateTime(request.PartnerTransactionDate),
                    SourceAccountNo = request.SourceAccountNo,
                    TransactionAmount = request.TransactionAmount,
                    RefNo1 = request.RefNo1,
                    RefNo2 = request.RefNo2,
                    RefNo3 = request.RefNo3,
                    RefNo4 = request.RefNo4,
                    RefNo5 = request.RefNo5,
                    TranMode = TranMode.Debit,
                    BankTxnId = $"{DateTimeHelper.BdNow:yyMMddHHmmss}{Random.Shared.Next(100000, 999999)}",
                    BankTxnDate = DateTimeHelper.BdNow,
                    TranStatus = TranStatus.Success,
                    SettlStatus = SettlementStatus.Pending,
                    ResponseCode = "200",
                    ResponseMessage = "Success"
                };

                await _context.DoTransactions.AddAsync(transaction);

                // ৩. ব্যালেন্স ডিডাক্ট
                wallet.Balance -= request.TransactionAmount;
                wallet.UpdatedAt = DateTimeHelper.BdNow;

                decimal balanceAfter = wallet.Balance;

                // ৪. সফল রেসপন্স অবজেক্ট তৈরি
                var successResponse = new DoTransactionResponse
                {
                    HttpCode = 200,
                    HttpStatus = "OK",
                    Message = "Toll amount deducted successfully.",
                    Body = new TransactionResultBody
                    {
                        BankTxnId = transaction.BankTxnId,
                        PartnerTxnId = transaction.PartnerTxnId,
                        TranStatus = transaction.TranStatus,
                        TransactionAmount = transaction.TransactionAmount
                    }
                };

                // ৫. SaveTransactionLogAsync কল করা
                await SaveTransactionLogAsync(
                    request: request,
                    response: successResponse,
                    requestTime: requestTime,
                    status: "Success",
                    requestType: TranLogRequestType.TollDeduction,
                    tranMode: TranMode.Debit,
                    sblTxnId: transaction.BankTxnId,
                    balanceBefore: balanceBefore,
                    balanceAfter: balanceAfter
                );

                // ৬. ট্রানজেকশন কমিক
                await dbTransaction.CommitAsync();

                await _context.Entry(transaction).ReloadAsync();

                _logger.LogInformation("Toll Deduction successful. BankTxnId: {BankTxnId}, Remaining Balance: {Balance}", transaction.BankTxnId, wallet.Balance);

                return successResponse;
            }
            catch (Exception ex)
            {
                await dbTransaction.RollbackAsync();
                _logger.LogError(ex, "Error occurred during DeductToll for PartnerTxnId: {PartnerTxnId}", request.PartnerTxnId);

                var errorResponse = new DoTransactionResponse
                {
                    HttpCode = 500,
                    HttpStatus = "Internal Server Error",
                    Message = "An error occurred while deducting toll amount."
                };

                // 👈 রোলব্যাক হবার পর আলাদাভাবে ফেল্ড অডিট লগ সেভ করা
                await SaveTransactionLogAsync(
                    request: request,
                    response: errorResponse,
                    requestTime: requestTime,
                    status: "Failed",
                    requestType: TranLogRequestType.TollDeduction,
                    tranMode: TranMode.Debit,
                    sblTxnId: "",
                    errorMessage: ex.Message
                );

                return errorResponse;
            }
        }
        public async Task<DoTransactionResponse> ReverseTollAsync(ReverseTransactionRequest request)
        {
            using var dbTransaction = await _context.Database.BeginTransactionAsync();
            var requestTime = DateTimeHelper.BdNow;

            try
            {
                // ১. পূর্বে করা মূল ট্রানজেকশনটি খুঁজে বের করা (TranStatus ছাড়া)
                var originalTxn = await _context.DoTransactions
                    .FirstOrDefaultAsync(t => t.PartnerTxnId == request.PartnerTxnId
                                           && t.PartnerId == request.PartnerId);

                if (originalTxn == null)
                {
                    _logger.LogWarning("Reversal Failed: Original transaction not found for PartnerTxnId: {PartnerTxnId}", request.PartnerTxnId);

                    var notFoundTxnResponse = new DoTransactionResponse
                    {
                        HttpCode = 404,
                        HttpStatus = "Not Found",
                        Message = "Original transaction not found to reverse."
                    };

                    await SaveTransactionLogAsync(
                        reverseRequest: request,
                        response: notFoundTxnResponse,
                        requestTime: requestTime,
                        status: "Failed",
                        requestType: TranLogRequestType.TollReverse,
                        tranMode: TranMode.Credit,
                        sblTxnId: "",
                        errorMessage: notFoundTxnResponse.Message
                    );

                    await dbTransaction.CommitAsync();
                    return notFoundTxnResponse;
                }

                // ২. ট্রানজেকশনটি ইতোমধ্যে রিভার্সড কিনা চেক করা (Correct Placement)
                if (originalTxn.TranStatus == TranStatus.Reversed)
                {
                    _logger.LogWarning("Reversal Failed: Transaction already reversed for PartnerTxnId: {PartnerTxnId}", request.PartnerTxnId);

                    var alreadyReversedResponse = new DoTransactionResponse
                    {
                        HttpCode = 409,
                        HttpStatus = "Conflict",
                        Message = "Transaction has already been reversed."
                    };

                    await SaveTransactionLogAsync(
                        reverseRequest: request,
                        response: alreadyReversedResponse,
                        requestTime: requestTime,
                        status: "Failed",
                        requestType: TranLogRequestType.TollReverse,
                        tranMode: TranMode.Credit,
                        sblTxnId: originalTxn.BankTxnId,
                        errorMessage: alreadyReversedResponse.Message
                    );

                    await dbTransaction.CommitAsync();
                    return alreadyReversedResponse;
                }

                // ৩. মূল ট্রানজেকশনটি Success স্ট্যাটাসে আছে কিনা তা যাচাই
                if (originalTxn.TranStatus != TranStatus.Success)
                {
                    _logger.LogWarning("Reversal Failed: Transaction is not in Success status. PartnerTxnId: {PartnerTxnId}, Current Status: {Status}",
                        request.PartnerTxnId, originalTxn.TranStatus);

                    var invalidStatusResponse = new DoTransactionResponse
                    {
                        HttpCode = 400,
                        HttpStatus = "Bad Request",
                        Message = "Only successful transactions can be reversed."
                    };

                    await SaveTransactionLogAsync(
                        reverseRequest: request,
                        response: invalidStatusResponse,
                        requestTime: requestTime,
                        status: "Failed",
                        requestType: TranLogRequestType.TollReverse,
                        tranMode: TranMode.Credit,
                        sblTxnId: originalTxn.BankTxnId,
                        errorMessage: invalidStatusResponse.Message
                    );

                    await dbTransaction.CommitAsync();
                    return invalidStatusResponse;
                }

                // ৪. ট্রানজেকশনের অ্যামাউন্ট মিলছে কিনা যাচাই
                if (originalTxn.TransactionAmount != request.TransactionAmount)
                {
                    _logger.LogWarning("Reversal Failed: Transaction amount mismatch for PartnerTxnId: {PartnerTxnId}. Expected: {Expected}, Got: {Got}",
                        request.PartnerTxnId, originalTxn.TransactionAmount, request.TransactionAmount);

                    var amountMismatchResponse = new DoTransactionResponse
                    {
                        HttpCode = 400,
                        HttpStatus = "Bad Request",
                        Message = "Transaction amount mismatch."
                    };

                    await SaveTransactionLogAsync(
                        reverseRequest: request,
                        response: amountMismatchResponse,
                        requestTime: requestTime,
                        status: "Failed",
                        requestType: TranLogRequestType.TollReverse,
                        tranMode: TranMode.Credit,
                        sblTxnId: originalTxn.BankTxnId,
                        errorMessage: amountMismatchResponse.Message
                    );

                    await dbTransaction.CommitAsync();
                    return amountMismatchResponse;
                }

                // ৫. ট্রানজেকশনটি ইতোমধ্যে EOD Settlement-এ প্রসেস হয়েছে কিনা তা যাচাই
                if (originalTxn.SettlStatus == SettlementStatus.Settled || originalTxn.SettlStatus == SettlementStatus.Processing)
                {
                    _logger.LogWarning("Reversal Failed: Transaction already settled for PartnerTxnId: {PartnerTxnId}", request.PartnerTxnId);

                    var settledResponse = new DoTransactionResponse
                    {
                        HttpCode = 400,
                        HttpStatus = "Bad Request",
                        Message = "Cannot reverse a transaction that has already been settled or is in processing."
                    };

                    await SaveTransactionLogAsync(
                        reverseRequest: request,
                        response: settledResponse,
                        requestTime: requestTime,
                        status: "Failed",
                        requestType: TranLogRequestType.TollReverse,
                        tranMode: TranMode.Credit,
                        sblTxnId: originalTxn.BankTxnId,
                        errorMessage: settledResponse.Message
                    );

                    await dbTransaction.CommitAsync();
                    return settledResponse;
                }

                // ৬. ওয়ালেট ভ্যালিডেশন
                var wallet = await _context.Wallets
                    .FirstOrDefaultAsync(w => w.WalletNo == request.PartnerId && w.Status == WalletStatus.Active);

                if (wallet == null)
                {
                    _logger.LogWarning("Reversal Failed: Active wallet not found for PartnerId: {PartnerId}", request.PartnerId);

                    var notFoundWalletResponse = new DoTransactionResponse
                    {
                        HttpCode = 404,
                        HttpStatus = "Not Found",
                        Message = "Active wallet not found."
                    };

                    await SaveTransactionLogAsync(
                        reverseRequest: request,
                        response: notFoundWalletResponse,
                        requestTime: requestTime,
                        status: "Failed",
                        requestType: TranLogRequestType.TollReverse,
                        tranMode: TranMode.Credit,
                        sblTxnId: originalTxn.BankTxnId,
                        errorMessage: notFoundWalletResponse.Message
                    );

                    await dbTransaction.CommitAsync();
                    return notFoundWalletResponse;
                }

                // অডিটের জন্য ওয়ালেটের আগের ব্যালেন্স সংরক্ষণ
                decimal balanceBefore = wallet.Balance;

                // ৭. মূল ট্রানজেকশনটির স্ট্যাটাস Reversed এ আপডেট করা
                originalTxn.TranStatus = TranStatus.Reversed;
                originalTxn.ResponseMessage = "Transaction Reversed";

                // ৮. নতুন Reversal Transaction আইডি তৈরি
                string newReversalBankTxnId = $"{DateTimeHelper.BdNow:yyMMddHHmmss}{Random.Shared.Next(100000, 999999)}_REV";

                // ৯. DoTransactions টেবিলে নতুন Credit Reversal এন্ট্রি তৈরি করা
                var newReversalTxn = new DoTransaction
                {
                    Id = Guid.NewGuid(),
                    PartnerId = request.PartnerId,
                    PartnerTxnId = $"{request.PartnerTxnId}_REV",
                    OriginalBankTxnId = originalTxn.BankTxnId,
                    TransactionAmount = request.TransactionAmount,
                    TranMode = TranMode.Credit,
                    BankTxnId = newReversalBankTxnId,
                    BankTxnDate = requestTime,
                    TranStatus = TranStatus.Success,
                    SettlStatus = SettlementStatus.Pending,
                    ResponseCode = "200",
                    ResponseMessage = "Toll Reversal Credit",
                };

                await _context.DoTransactions.AddAsync(newReversalTxn);

                // ১০. ওয়ালেটে ব্যালেন্স রিফান্ড/ক্রেডিট
                wallet.Balance += request.TransactionAmount;
                wallet.UpdatedAt = DateTimeHelper.BdNow;

                decimal balanceAfter = wallet.Balance;

                // ১১. সফল রেসপন্স অবজেক্ট তৈরি
                var successResponse = new DoTransactionResponse
                {
                    HttpCode = 200,
                    HttpStatus = "OK",
                    Message = "Transaction reversed and balance refunded successfully.",
                    Body = new TransactionResultBody
                    {
                        BankTxnId = newReversalBankTxnId,
                        PartnerTxnId = originalTxn.PartnerTxnId,
                        TranStatus = newReversalTxn.TranStatus,
                        TransactionAmount = newReversalTxn.TransactionAmount
                    }
                };

                // ১২. Log & Database Save
                await SaveTransactionLogAsync(
                    reverseRequest: request,
                    response: successResponse,
                    requestTime: requestTime,
                    status: "Success",
                    requestType: TranLogRequestType.TollReverse,
                    tranMode: TranMode.Credit,
                    sblTxnId: newReversalBankTxnId,
                    balanceBefore: balanceBefore,
                    balanceAfter: balanceAfter
                );

                await dbTransaction.CommitAsync();

                _logger.LogInformation("Reversal successful. New Reversal TxnId: {ReversalTxnId}, Original TxnId: {OriginalTxnId}, Updated Balance: {Balance}",
                    newReversalBankTxnId, originalTxn.BankTxnId, wallet.Balance);

                return successResponse;
            }
            catch (Exception ex)
            {
                await dbTransaction.RollbackAsync();
                _logger.LogError(ex, "Error occurred during Reversal for PartnerTxnId: {PartnerTxnId}", request.PartnerTxnId);

                var errorResponse = new DoTransactionResponse
                {
                    HttpCode = 500,
                    HttpStatus = "Internal Server Error",
                    Message = "An error occurred while processing the transaction reversal."
                };

                // 👈 সিস্টেমে ফেল্ড অডিট লগ পারসিস্ট করা
                await SaveTransactionLogAsync(
                    reverseRequest: request,
                    response: errorResponse,
                    requestTime: requestTime,
                    status: "Failed",
                    requestType: TranLogRequestType.TollReverse,
                    tranMode: TranMode.Credit,
                    sblTxnId: "",
                    errorMessage: ex.Message
                );

                return errorResponse;
            }
        }
        #endregion

        // ৩. ট্রানজেকশন রিকনসিলিয়েশন (Reconciliation & Idempotency Audit)
        public async Task<ReconcileTransactionResponse> ReconcileTransactionAsync(ReconcileTransactionRequest request)
        {
            var requestTime = DateTimeHelper.BdNow;

            // ১. প্রাথমিক ভ্যালিডেশন ও স্পেস ক্লিনিং
            string? partnerTxnId = request.PartnerTxnId?.Trim();
            string? referenceId = request.ReferenceId?.Trim();

            if (string.IsNullOrWhiteSpace(partnerTxnId) && string.IsNullOrWhiteSpace(referenceId))
            {
                var badRequestResponse = new ReconcileTransactionResponse
                {
                    HttpCode = 400,
                    HttpStatus = "Bad Request",
                    Message = "Either PartnerTxnId or ReferenceId must be provided."
                };

                await SaveTransactionLogAsync(
                    reconcileRequest: request,
                    reconcileResponse: badRequestResponse,
                    requestTime: requestTime,
                    status: "Failed",
                    requestType: TranLogRequestType.Reconcile,
                    errorMessage: badRequestResponse.Message
                );

                return badRequestResponse;
            }

            bool isTollRequest = !string.IsNullOrWhiteSpace(partnerTxnId);
            string searchTxnId = isTollRequest ? partnerTxnId! : referenceId!;

            try
            {
                // ২. Primary Check: DoTransactions টেবিলে সফল/প্রসেসড রেকর্ড খোঁজা (Index-Friendly আলাদা কুয়েরি)
                DoTransaction? transaction = null;

                if (isTollRequest)
                {
                    transaction = await _context.DoTransactions
                        .AsNoTracking()
                        .FirstOrDefaultAsync(t => t.PartnerTxnId == searchTxnId && t.TranMode == TranMode.Debit);
                }
                else
                {
                    transaction = await _context.DoTransactions
                        .AsNoTracking()
                        .FirstOrDefaultAsync(t => t.RefNo1 == searchTxnId
                                               && t.TranMode == TranMode.Credit
                                               && string.IsNullOrEmpty(t.OriginalBankTxnId));
                }

                // Case 1: ডাটাবেজে সফলভাবে এক্সিকিউট ও সেভ হয়েছিল
                if (transaction != null)
                {
                    string reconStatus;
                    string statusMessage;

                    if (transaction.TranStatus == TranStatus.Success)
                    {
                        reconStatus = ReconStatus.Success;
                        statusMessage = "Transaction executed successfully.";
                    }
                    else if (transaction.TranStatus == TranStatus.Reversed)
                    {
                        reconStatus = ReconStatus.Failed;
                        statusMessage = "Transaction was reversed/refunded.";
                    }
                    else
                    {
                        reconStatus = ReconStatus.Failed;
                        statusMessage = $"Transaction ended with status: {transaction.TranStatus}.";
                    }

                    var successReconResponse = new ReconcileTransactionResponse
                    {
                        HttpCode = 200,
                        HttpStatus = "OK",
                        Message = statusMessage,
                        Body = new ReconcileResultBody
                        {
                            PartnerTxnId = transaction.PartnerTxnId ?? string.Empty,
                            ReferenceId = isTollRequest ? string.Empty : (transaction.RefNo1 ?? string.Empty),
                            WalletNo = transaction.PartnerId ?? string.Empty,
                            PartnerId = transaction.PartnerId ?? string.Empty,
                            BankTxnId = transaction.BankTxnId,
                            ReconStatus = reconStatus,
                            TransactionAmount = transaction.TransactionAmount,
                            SourceAccountNo = transaction.SourceAccountNo,
                            TranMode = transaction.TranMode,
                            TransactionDate = transaction.BankTxnDate
                        }
                    };

                    await SaveTransactionLogAsync(
                        reconcileRequest: request,
                        reconcileResponse: successReconResponse,
                        requestTime: requestTime,
                        status: "Success",
                        requestType: TranLogRequestType.Reconcile,
                        tranMode: transaction.TranMode,
                        sblTxnId: transaction.BankTxnId
                    );

                    return successReconResponse;
                }

                // ৩. Secondary Check: TransactionLogs টেবিলে ব্যর্থ ট্রানজেকশন রেকর্ড খোঁজা
                // টোল ও টপ-আপ উভয়ের আইডেন্টিফায়ারই TransactionLogs টেবিলে PartnerTxnId-তে সংরক্ষিত থাকে
                var failedLog = await _context.TransactionLogs
                    .AsNoTracking()
                    .Where(l => l.RequestType != TranLogRequestType.Reconcile && l.PartnerTxnId == searchTxnId)
                    .OrderByDescending(l => l.RequestTimestamp)
                    .FirstOrDefaultAsync();

                // Case 2: রিকোয়েস্ট এসেছিল কিন্তু ভ্যালিডেশন বা সিস্টেম এররে ফেইল করেছিল
                if (failedLog != null)
                {
                    var failedReconResponse = new ReconcileTransactionResponse
                    {
                        HttpCode = 200,
                        HttpStatus = "OK",
                        Message = !string.IsNullOrWhiteSpace(failedLog.ResponseMessage)
                            ? failedLog.ResponseMessage
                            : "Transaction attempted but failed during execution.",
                        Body = new ReconcileResultBody
                        {
                            PartnerTxnId = isTollRequest ? searchTxnId : string.Empty,
                            ReferenceId = !isTollRequest ? searchTxnId : string.Empty,
                            WalletNo = failedLog.PartnerId ?? string.Empty,
                            PartnerId = failedLog.PartnerId ?? string.Empty,
                            BankTxnId = failedLog.SblTxnId ?? string.Empty,
                            ReconStatus = ReconStatus.Failed,
                            TransactionAmount = failedLog.TransactionAmount ?? 0,
                            SourceAccountNo = failedLog.AccountNo ?? string.Empty,
                            TranMode = failedLog.TranMode ?? string.Empty,
                            TransactionDate = failedLog.RequestTimestamp
                        }
                    };

                    await SaveTransactionLogAsync(
                        reconcileRequest: request,
                        reconcileResponse: failedReconResponse,
                        requestTime: requestTime,
                        status: "Success",
                        requestType: TranLogRequestType.Reconcile,
                        tranMode: failedLog.TranMode,
                        sblTxnId: failedLog.SblTxnId
                    );

                    return failedReconResponse;
                }

                // Case 3: রিকোয়েস্ট সিস্টেমে কখনই আসেনি (Not Found)
                var notFoundResponse = new ReconcileTransactionResponse
                {
                    HttpCode = 404,
                    HttpStatus = "Not Found",
                    Message = "No transaction record found with the provided identifier.",
                    Body = new ReconcileResultBody
                    {
                        PartnerTxnId = isTollRequest ? searchTxnId : string.Empty,
                        ReferenceId = !isTollRequest ? searchTxnId : string.Empty,
                        WalletNo = string.Empty,
                        PartnerId = string.Empty,
                        BankTxnId = string.Empty,
                        ReconStatus = ReconStatus.Failed,
                        TransactionAmount = 0,
                        SourceAccountNo = string.Empty,
                        TranMode = string.Empty,
                        TransactionDate = null
                    }
                };

                await SaveTransactionLogAsync(
                    reconcileRequest: request,
                    reconcileResponse: notFoundResponse,
                    requestTime: requestTime,
                    status: "Failed",
                    requestType: TranLogRequestType.Reconcile,
                    errorMessage: notFoundResponse.Message
                );

                return notFoundResponse;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error occurred during Reconciliation for Identifier: {SearchTxnId}", searchTxnId);

                var errorResponse = new ReconcileTransactionResponse
                {
                    HttpCode = 500,
                    HttpStatus = "Internal Server Error",
                    Message = "An error occurred while handling the reconciliation request."
                };

                await SaveTransactionLogAsync(
                    reconcileRequest: request,
                    reconcileResponse: errorResponse,
                    requestTime: requestTime,
                    status: "Failed",
                    requestType: TranLogRequestType.Reconcile,
                    errorMessage: ex.Message
                );

                return errorResponse;
            }
        }

        private async Task SaveTransactionLogAsync(
            DoTransactionRequest request = null,
            DoTransactionResponse response = null,
            DateTime requestTime = default,
            string status = null,
            string requestType = null,
            string tranMode = null,
            string sblTxnId = null,
            decimal? balanceBefore = null,
            decimal? balanceAfter = null,
            string errorMessage = null,
            ReverseTransactionRequest reverseRequest = null,
            TopUpRequest topUpRequest = null,
            TopUpResponse topUpResponse = null,
            ReconcileTransactionRequest reconcileRequest = null,
            ReconcileTransactionResponse reconcileResponse = null,
            DatabaseContext dbContext = null)
        {
            try
            {
                // dbContext পাঠানো হলে সেটা ব্যবহার করবে, না পাঠালে মূল _context ব্যবহার করবে
                var activeContext = dbContext ?? _context;

                // ১. রিকোয়েস্ট থেকে ফিল্ড এক্সট্র্যাক্ট করা (Tuple Type Explicitly Casted)
                string partnerId = null;
                string partnerTxnId = null;
                string accountNo = null;
                decimal? transactionAmount = null;
                object activeRequest = null;

                if (request != null)
                {
                    partnerId = request.PartnerId;
                    partnerTxnId = request.PartnerTxnId;
                    accountNo = request.SourceAccountNo;
                    transactionAmount = request.TransactionAmount;
                    activeRequest = request;
                }
                else if (reverseRequest != null)
                {
                    partnerId = reverseRequest.PartnerId;
                    partnerTxnId = reverseRequest.PartnerTxnId;
                    transactionAmount = reverseRequest.TransactionAmount;
                    activeRequest = reverseRequest;
                }
                else if (topUpRequest != null)
                {
                    partnerId = topUpRequest.WalletNo;
                    partnerTxnId = topUpRequest.ReferenceId;
                    accountNo = topUpRequest.SourceAccountNo;
                    transactionAmount = topUpRequest.TransactionAmount;
                    activeRequest = topUpRequest;
                }
                else if (reconcileRequest != null)
                {
                    partnerTxnId = reconcileRequest.PartnerTxnId ?? reconcileRequest.ReferenceId;
                    activeRequest = reconcileRequest;
                }

                // ২. রেসপন্স থেকে ফিল্ড এক্সট্র্যাক্ট করা
                string httpCode = null;
                string responseMsg = errorMessage;

                if (response != null)
                {
                    httpCode = response.HttpCode.ToString();
                    responseMsg ??= response.Message;
                }
                else if (topUpResponse != null)
                {
                    httpCode = topUpResponse.HttpCode.ToString();
                    responseMsg ??= topUpResponse.Message;
                }
                else if (reconcileResponse != null)
                {
                    httpCode = reconcileResponse.HttpCode.ToString();
                    responseMsg ??= reconcileResponse.Message;
                }

                object activeResponse = (object)response ?? (object)topUpResponse ?? (object)reconcileResponse;

                // ৩. লগার অবজেক্ট তৈরি
                var log = new TransactionLog
                {
                    Id = Guid.NewGuid(),
                    PartnerId = partnerId,
                    PartnerTxnId = partnerTxnId,
                    RequestType = requestType,
                    RequestData = activeRequest != null ? JsonSerializer.Serialize(activeRequest) : null,
                    ResponseData = activeResponse != null ? JsonSerializer.Serialize(activeResponse) : null,
                    ResponseCode = httpCode,
                    ResponseMessage = responseMsg,
                    RequestTimestamp = requestTime == default ? DateTime.Now : requestTime,
                    ResponseTimestamp = DateTime.Now,
                    Status = status,
                    SblTxnId = sblTxnId,
                    AccountNo = accountNo ?? "",
                    TransactionAmount = transactionAmount,
                    BalanceBefore = balanceBefore,
                    BalanceAfter = balanceAfter,
                    TranMode = tranMode
                };

                // ✅ _context এর বদলে activeContext ব্যবহার করা হয়েছে
                await activeContext.TransactionLogs.AddAsync(log);
                await activeContext.SaveChangesAsync();
            }
            catch (Exception ex)
            {
                string txnId = request?.PartnerTxnId ?? reverseRequest?.PartnerTxnId ?? topUpRequest?.ReferenceId ?? reconcileRequest?.PartnerTxnId ?? reconcileRequest?.ReferenceId;
                _logger.LogError(ex, "Failed to write TransactionLog for TxnId: {TxnId}", txnId);
            }
        }
    }
}