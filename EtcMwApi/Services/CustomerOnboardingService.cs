using Etc.Shared.Constants;
using Etc.Shared.DTOs;
using Etc.Shared.Interfaces;
using Etc.Shared.Models;
using EtcMwApi.Data;
using Microsoft.EntityFrameworkCore;

namespace EtcMwApi.Services
{
    public class CustomerOnboardingService : ICustomerOnboardingService
    {
        private readonly DatabaseContext _context;
        private readonly IRhdApiService _rhdApiService;
        private readonly IOtpService _otpService;
        private readonly ILogger<CustomerOnboardingService> _logger;

        public CustomerOnboardingService(
            DatabaseContext context,
            IRhdApiService rhdApiService,
            IOtpService otpService,
            ILogger<CustomerOnboardingService> logger)
        {
            _context = context;
            _rhdApiService = rhdApiService;
            _otpService = otpService;
            _logger = logger;
        }

        // ==========================================
        // PUBLIC ONBOARDING METHODS
        // ==========================================

        public async Task<CustomerOnboardingResponseDto> RegisterFullCustomerAsync(RegisterFullCustomerDto dto)
        {
            try
            {
                await ValidateMobileNumberAvailabilityAsync(dto.MobileNo);
                await ValidateLocalVehicleExistenceAsync(dto.VehicleRegistrationNumber);

                // 1. Common External Check
                var rhdVehicleData = await FetchAndValidateRhdVehicleAsync(dto.VehicleRegistrationNumber, dto.CompanyOid);

                using var transaction = await _context.Database.BeginTransactionAsync();
                try
                {
                    var now = DateTimeHelper.BdNow;

                    var customer = new Customer
                    {
                        Id = Guid.NewGuid(),
                        CustomerId = CustomerIdGenerator.GenerateCustomerId(),
                        Name = dto.CustomerName,
                        Email = dto.Email,
                        DateOfBirth = dto.DateOfBirth.HasValue
                            ? DateTime.SpecifyKind(dto.DateOfBirth.Value, DateTimeKind.Utc)
                            : null,
                        FatherName = dto.FatherName,
                        MotherName = dto.MotherName,
                        RegistrationDate = now,
                        Status = CustomerStatus.Active,
                        CreatedAt = now,
                        UpdatedAt = now
                    };
                    await _context.Customers.AddAsync(customer);

                    var wallet = await CreateWalletEntityAsync(customer.Id, dto.MobileNo);

                    // 2. Common Mapping
                    var vehicle = MapToVehicleInformation(dto.VehicleRegistrationNumber, wallet.Id, rhdVehicleData);

                    await _context.Vehicles.AddAsync(vehicle);
                    await _context.SaveChangesAsync();

                    // 3. Common Remote Registration
                    await ConfirmRhdRegistrationAsync(
                        vehicle.VehicleRegistrationNumber, // 👈 পরিবর্তন ১: RHD-তে নর্মালাইজড নম্বর যাবে
                        wallet.MobileNo,
                        wallet.WalletNo,
                        dto.CompanyOid,
                        "Full Customer Onboarding with Vehicle");

                    await transaction.CommitAsync();
                    _logger.LogInformation("Full customer onboarding completed successfully. CustomerId: {CustomerId}", customer.CustomerId);

                    // 4. Response DTO Return (200 OK)
                    return new CustomerOnboardingResponseDto
                    {
                        HttpCode = 200,
                        HttpStatus = "OK",
                        CustomerId = customer.CustomerId,
                        Name = customer.Name,
                        MobileNo = wallet.MobileNo,
                        WalletNo = wallet.WalletNo,
                        VehicleRegistrationNumber = vehicle.VehicleRegistrationNumber, // 👈 পরিবর্তন ২: রেসপন্স ফিল্ডে নর্মালাইজড নম্বর
                        Message = $"Customer : {customer.CustomerId} onboarding completed successfully with wallet : {wallet.WalletNo} and vehicle : {vehicle.VehicleRegistrationNumber}" // 👈 পরিবর্তন ৩: মেসেজেও নর্মালাইজড নম্বর
                    };
                }
                catch (Exception)
                {
                    await transaction.RollbackAsync();
                    throw;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to register full customer.");

                return new CustomerOnboardingResponseDto
                {
                    HttpCode = ex is KeyNotFoundException ? 404 : (ex is ArgumentException || ex is InvalidOperationException ? 400 : 500),
                    HttpStatus = ex is KeyNotFoundException ? "Not Found" : (ex is ArgumentException || ex is InvalidOperationException ? "Bad Request" : "Internal Server Error"),
                    Message = ex.Message
                };
            }
        }

        public async Task<SendWalletOtpResponseDto> SendWalletCreationOtpAsync(SendWalletOtpRequestDto dto)
        {
            try
            {
                // ১. কাস্টমার ভ্যালিডেশন
                var customer = await _context.Customers.FindAsync(dto.CustomerGuid)
                    ?? throw new KeyNotFoundException($"Customer not found with ID: {dto.CustomerGuid}");

                // ২. লোকাল ডাটাবেজ প্রাক-যাচাই (Mobile ও Vehicle)
                await ValidateMobileNumberAvailabilityAsync(dto.NewMobileNo);
                await ValidateLocalVehicleExistenceAsync(dto.VehicleRegistrationNumber);

                // ৩. এক্সটার্নাল RHD চেক (গাড়িটি অন্য কারও আন্ডারে রেজিস্টার্ড কিনা)
                await FetchAndValidateRhdVehicleAsync(dto.VehicleRegistrationNumber, dto.CompanyOid);

                // ৪. ইউনিক OTP Reference ID তৈরি
                string refId = $"ETC{DateTimeHelper.BdNow:yyMMddHHmmss}{Random.Shared.Next(1000, 9999)}";

                // ৫. SBL OTP সার্ভিসের মাধ্যমে SMS প্রেরণ
                var otpResult = await _otpService.SendOtpAsync(dto.NewMobileNo, refId);
                if (!otpResult.Success)
                {
                    _logger.LogWarning("Failed to send wallet creation OTP to Mobile: {MobileNo}. Reason: {Reason}",
                        dto.NewMobileNo, otpResult.Message);

                    return new SendWalletOtpResponseDto
                    {
                        HttpCode = 400,
                        HttpStatus = "Bad Request",
                        Message = otpResult.Message
                    };
                }

                _logger.LogInformation("Wallet creation OTP sent successfully to Mobile: {MobileNo}, RefId: {RefId}",
                    dto.NewMobileNo, refId);

                // ৬. সফল রেসপন্স (200 OK সহ OtpRefId রিটার্ন)
                return new SendWalletOtpResponseDto
                {
                    HttpCode = 200,
                    HttpStatus = "OK",
                    Message = $"OTP sent successfully to {dto.NewMobileNo}",
                    OtpRefId = refId
                };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to send wallet creation OTP for CustomerId: {CustomerId}", dto.CustomerGuid);

                return new SendWalletOtpResponseDto
                {
                    HttpCode = ex is KeyNotFoundException ? 404 : (ex is ArgumentException || ex is InvalidOperationException ? 400 : 500),
                    HttpStatus = ex is KeyNotFoundException ? "Not Found" : (ex is ArgumentException || ex is InvalidOperationException ? "Bad Request" : "Internal Server Error"),
                    Message = ex.Message
                };
            }
        }

        public async Task<VehicleOnboardingResponseDto> CreateNewWalletAsync(CreateNewWalletDto dto)
        {
            try
            {
                // ০. ওটিপি যাচাইকরণ (DB বা RHD অপারেশনের পূর্বেই Fail-Fast নিশ্চিত করা)
                var otpVerification = await _otpService.VerifyOtpAsync(dto.NewMobileNo, dto.OtpRefId, dto.Otp);
                if (!otpVerification.Success)
                {
                    _logger.LogWarning("Wallet creation rejected due to invalid OTP for Mobile: {MobileNo}, RefId: {RefId}",
                        dto.NewMobileNo, dto.OtpRefId);

                    return new VehicleOnboardingResponseDto
                    {
                        HttpCode = 400,
                        HttpStatus = "Bad Request",
                        Message = otpVerification.Message
                    };
                }

                // ১. লোকাল ডাটাবেজ প্রাক-যাচাই
                var customer = await _context.Customers.FindAsync(dto.CustomerGuid)
                    ?? throw new KeyNotFoundException($"Customer not found with ID: {dto.CustomerGuid}");

                await ValidateMobileNumberAvailabilityAsync(dto.NewMobileNo);
                await ValidateLocalVehicleExistenceAsync(dto.VehicleRegistrationNumber);

                // ২. এক্সটার্নাল RHD চেক
                var rhdVehicleData = await FetchAndValidateRhdVehicleAsync(dto.VehicleRegistrationNumber, dto.CompanyOid);

                using var transaction = await _context.Database.BeginTransactionAsync();
                try
                {
                    // ৩. ওয়ালেট তৈরি
                    var wallet = await CreateWalletEntityAsync(customer.Id, dto.NewMobileNo);

                    // ৪. ভেহিকেল ম্যাপিং ও সেভ
                    var vehicle = MapToVehicleInformation(dto.VehicleRegistrationNumber, wallet.Id, rhdVehicleData);

                    await _context.Vehicles.AddAsync(vehicle);
                    await _context.SaveChangesAsync();

                    // ৫. রিমোট RHD রেজিস্ট্রেশন কনফার্ম করা
                    await ConfirmRhdRegistrationAsync(
                        vehicle.VehicleRegistrationNumber,
                        wallet.MobileNo,
                        wallet.WalletNo,
                        dto.CompanyOid,
                        "New Wallet Creation & Vehicle Registration");

                    await transaction.CommitAsync();
                    _logger.LogInformation("New Wallet {WalletNo} and Vehicle registered for CustomerId: {CustomerId}",
                        wallet.WalletNo, customer.CustomerId);

                    // ৬. সফল রেসপন্স রিটার্ন (200 OK)
                    return new VehicleOnboardingResponseDto
                    {
                        HttpCode = 200,
                        HttpStatus = "OK",
                        VehicleGuid = vehicle.Id,
                        VehicleRegistrationNumber = vehicle.VehicleRegistrationNumber,
                        WalletGuid = wallet.Id,
                        WalletNo = wallet.WalletNo,
                        MobileNo = wallet.MobileNo,
                        BrtaClass = vehicle.BrtaClass,
                        RhdClass = vehicle.RhdClass,
                        ChassisNo = vehicle.ChassisNo,
                        AddedAt = DateTimeHelper.BdNow,
                        Message = $"Vehicle : {vehicle.VehicleRegistrationNumber} successfully registered and added to wallet : {wallet.WalletNo}"
                    };
                }
                catch (Exception)
                {
                    await transaction.RollbackAsync();
                    throw;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to create new wallet for customer: {CustomerId}", dto.CustomerGuid);

                return new VehicleOnboardingResponseDto
                {
                    HttpCode = ex is KeyNotFoundException ? 404 : (ex is ArgumentException || ex is InvalidOperationException ? 400 : 500),
                    HttpStatus = ex is KeyNotFoundException ? "Not Found" : (ex is ArgumentException || ex is InvalidOperationException ? "Bad Request" : "Internal Server Error"),
                    Message = ex.Message
                };
            }
        }

        #region "CreateNewWalletAsync before otp"
        //public async Task<VehicleOnboardingResponseDto> CreateNewWalletAsync(CreateNewWalletDto dto)
        //{
        //    try
        //    {
        //        var customer = await _context.Customers.FindAsync(dto.CustomerGuid)
        //            ?? throw new KeyNotFoundException($"Customer not found with ID: {dto.CustomerGuid}");

        //        await ValidateMobileNumberAvailabilityAsync(dto.NewMobileNo);
        //        await ValidateLocalVehicleExistenceAsync(dto.VehicleRegistrationNumber);

        //        // 1. Common External Check
        //        var rhdVehicleData = await FetchAndValidateRhdVehicleAsync(dto.VehicleRegistrationNumber, dto.CompanyOid);

        //        using var transaction = await _context.Database.BeginTransactionAsync();
        //        try
        //        {
        //            var wallet = await CreateWalletEntityAsync(customer.Id, dto.NewMobileNo);

        //            // 2. Common Mapping
        //            var vehicle = MapToVehicleInformation(dto.VehicleRegistrationNumber, wallet.Id, rhdVehicleData);

        //            await _context.Vehicles.AddAsync(vehicle);
        //            await _context.SaveChangesAsync();

        //            // 3. Common Remote Registration
        //            await ConfirmRhdRegistrationAsync(
        //                dto.VehicleRegistrationNumber,
        //                wallet.MobileNo,
        //                wallet.WalletNo,
        //                dto.CompanyOid,
        //                "New Wallet Creation & Vehicle Registration");

        //            await transaction.CommitAsync();
        //            _logger.LogInformation("New Wallet {WalletNo} and Vehicle registered for CustomerId: {CustomerId}", wallet.WalletNo, customer.CustomerId);

        //            // 4. Response DTO Return (200 OK)
        //            return new VehicleOnboardingResponseDto
        //            {
        //                HttpCode = 200,
        //                HttpStatus = "OK",
        //                VehicleGuid = vehicle.Id,
        //                VehicleRegistrationNumber = vehicle.VehicleRegistrationNumber,
        //                WalletGuid = wallet.Id,
        //                WalletNo = wallet.WalletNo,
        //                MobileNo = wallet.MobileNo,
        //                BrtaClass = vehicle.BrtaClass,
        //                RhdClass = vehicle.RhdClass,
        //                ChassisNo = vehicle.ChassisNo,
        //                AddedAt = DateTimeHelper.BdNow,
        //                Message = $"Vehicle : {vehicle.VehicleRegistrationNumber} successfully registered and added to wallet : {wallet.WalletNo}"
        //            };
        //        }
        //        catch (Exception)
        //        {
        //            await transaction.RollbackAsync();
        //            throw;
        //        }
        //    }
        //    catch (Exception ex)
        //    {
        //        _logger.LogError(ex, "Failed to create new wallet for customer: {CustomerId}", dto.CustomerGuid);

        //        return new VehicleOnboardingResponseDto
        //        {
        //            HttpCode = ex is KeyNotFoundException ? 404 : (ex is ArgumentException || ex is InvalidOperationException ? 400 : 500),
        //            HttpStatus = ex is KeyNotFoundException ? "Not Found" : (ex is ArgumentException || ex is InvalidOperationException ? "Bad Request" : "Internal Server Error"),
        //            Message = ex.Message
        //        };
        //    }
        //}

        #endregion

        public async Task<VehicleOnboardingResponseDto> AddVehicleToWalletAsync(AddVehicleToWalletDto dto)
        {
            try
            {
                // ১. লোকাল ডাটাবেজ প্রাক-যাচাই
                var wallet = await _context.Wallets.FindAsync(dto.WalletGuid)
                    ?? throw new KeyNotFoundException($"Wallet not found with ID: {dto.WalletGuid}");

                await ValidateLocalVehicleExistenceAsync(dto.VehicleRegistrationNumber);

                // ২. এক্সটার্নাল RHD ইনকোয়ারি
                var rhdVehicleData = await FetchAndValidateRhdVehicleAsync(dto.VehicleRegistrationNumber, dto.CompanyOid);

                // Vehicle অবজেক্ট ম্যাপ করে নর্মালাইজড নম্বর তৈরি করা এবং RHD API-তে রেজিস্ট্রেশন সম্পন্ন করা
                var vehicle = MapToVehicleInformation(dto.VehicleRegistrationNumber, wallet.Id, rhdVehicleData);

                // ৩. RHD API-তে রেজিস্ট্রেশন সম্পন্ন করা
                await ConfirmRhdRegistrationAsync(
                    vehicle.VehicleRegistrationNumber,
                    wallet.MobileNo,
                    wallet.WalletNo,
                    dto.CompanyOid,
                    "Vehicle linked to existing wallet via Onboarding");

                // ৪. লোকাল ডাটাবেজে সেভ করা এবং Compensation Logic
                try
                {
                    await _context.Vehicles.AddAsync(vehicle);
                    await _context.SaveChangesAsync();

                    _logger.LogInformation("New vehicle {RegNo} successfully added to Wallet {WalletNo}",
                        vehicle.VehicleRegistrationNumber, wallet.WalletNo);

                    // 5. Response DTO Return (200 OK)
                    return new VehicleOnboardingResponseDto
                    {
                        HttpCode = 200,
                        HttpStatus = "OK",
                        VehicleGuid = vehicle.Id,
                        VehicleRegistrationNumber = vehicle.VehicleRegistrationNumber,
                        WalletGuid = wallet.Id,
                        WalletNo = wallet.WalletNo,
                        MobileNo = wallet.MobileNo,
                        BrtaClass = vehicle.BrtaClass,
                        RhdClass = vehicle.RhdClass,
                        ChassisNo = vehicle.ChassisNo,
                        AddedAt = DateTimeHelper.BdNow,
                        Message = $"Vehicle : {vehicle.VehicleRegistrationNumber} successfully registered and added to wallet : {wallet.WalletNo}"
                    };
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Local DB save failed for vehicle {RegNo} after successful RHD Registration. Initiating RHD Compensation...", vehicle.VehicleRegistrationNumber);

                    // 6. Compensating Transaction: লোকাল DB ফেল করলে RHD-র রেজিস্ট্রেশন রিভার্ট করা
                    try
                    {
                        var unregisterRequest = new VehicleUnregisterRequest
                        {
                            VehicleRegistrationNumber = dto.VehicleRegistrationNumber,
                            CompanyOid = dto.CompanyOid,
                            WalletNumber = wallet.WalletNo,
                            Status = 0 // Inactive
                        };

                        var unregisterResult = await _rhdApiService.UnregisterVehicle(unregisterRequest);
                        if (!unregisterResult.Success)
                        {
                            _logger.LogCritical("CRITICAL: Failed to compensate/unregister vehicle {RegNo} on RHD! Manual intervention required. Error: {Message}",
                                dto.VehicleRegistrationNumber, unregisterResult.Message);
                        }
                    }
                    catch (Exception rollbackEx)
                    {
                        _logger.LogCritical(rollbackEx, "CRITICAL: Exception occurred while trying to compensate/unregister vehicle {RegNo} from RHD.",
                            vehicle.VehicleRegistrationNumber);
                    }

                    return new VehicleOnboardingResponseDto
                    {
                        HttpCode = 500,
                        HttpStatus = "Internal Server Error",
                        Message = "Failed to save vehicle details in local database. The RHD registration has been reverted."
                    };
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to add vehicle to wallet for WalletGuid: {WalletGuid}", dto.WalletGuid);

                return new VehicleOnboardingResponseDto
                {
                    HttpCode = ex is KeyNotFoundException ? 404 : (ex is ArgumentException || ex is InvalidOperationException ? 400 : 500),
                    HttpStatus = ex is KeyNotFoundException ? "Not Found" : (ex is ArgumentException || ex is InvalidOperationException ? "Bad Request" : "Internal Server Error"),
                    Message = ex.Message
                };
            }
        }

        public async Task<VehicleUnregisterResponse> UnregisterVehicleAsync(VehicleUnregisterDto dto)
        {
            // [UPDATED] ইনপুট স্পেস ও কেস নর্মালাইজেশন
            string normalizedWalletNo = dto.WalletNo.Trim();
            string normalizedRegNo = dto.VehicleRegistrationNumber.Trim().ToUpper();

            var rdhRequest = new VehicleUnregisterRequest
            {
                VehicleRegistrationNumber = normalizedRegNo,
                CompanyOid = dto.CompanyOid,
                WalletNumber = normalizedWalletNo,
                Status = 0
            };

            // 1. External RHD API Call
            var result = await _rhdApiService.UnregisterVehicle(rdhRequest);

            if (!result.Success)
            {
                _logger.LogWarning("RHD Vehicle Unregistration failed for Vehicle: {RegNo}, Message: {Message}",
                    normalizedRegNo, result.Message);

                result.HttpCode = result.StatusCode > 0 ? result.StatusCode : 400;
                result.HttpStatus = "Bad Request";
                return result;
            }

            // 2. Local Database Transaction Update
            using var transaction = await _context.Database.BeginTransactionAsync();
            try
            {
                // [UPDATED] Fetch Wallet using trimmed WalletNumber
                var wallet = await _context.Wallets
                    .FirstOrDefaultAsync(w => w.WalletNo.Trim() == normalizedWalletNo);

                if (wallet == null)
                {
                    await transaction.RollbackAsync();
                    return new VehicleUnregisterResponse
                    {
                        HttpCode = 404,
                        HttpStatus = "Not Found",
                        StatusCode = 404,
                        Success = false,
                        Reason = "NOT_FOUND",
                        Message = "Wallet record not found in local database."
                    };
                }

                // [UPDATED] Fetch corresponding Active Vehicle record (case-insensitive)
                var vehicle = await _context.Vehicles
                    .FirstOrDefaultAsync(v => v.WalletId == wallet.Id &&
                                              v.VehicleRegistrationNumber.ToUpper() == normalizedRegNo &&
                                              v.Status == VehicleStatus.Active);

                // [UPDATED] Active গাড়ি না পাওয়া গেলে 404 রিটার্ন করা
                if (vehicle == null)
                {
                    await transaction.RollbackAsync();
                    return new VehicleUnregisterResponse
                    {
                        HttpCode = 404,
                        HttpStatus = "Not Found",
                        StatusCode = 404,
                        Success = false,
                        Reason = "NOT_FOUND",
                        Message = $"Active vehicle {normalizedRegNo} not found under wallet {normalizedWalletNo}."
                    };
                }

                // Soft Delete: পূর্বের রেকর্ডটি ইতিহাস হিসেবে রেখে Status = Inactive করা
                vehicle.Status = VehicleStatus.Inactive;
                vehicle.UnregisterDate = DateTimeHelper.BdNow;

                // GL settlement queue for refund
                await ProcessGlSettlementForUnregisterAsync(wallet);

                await _context.SaveChangesAsync();
                await transaction.CommitAsync();

                _logger.LogInformation("Successfully unregistered vehicle {RegNo} and set status to Inactive in local DB.",
                    normalizedRegNo);

                result.HttpCode = 200;
                result.HttpStatus = "OK";
                result.StatusCode = 200;
                result.Success = true;
                result.Message = "Vehicle unregistered successfully.";
                return result;
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync();
                _logger.LogError(ex, "Failed to update local DB records during vehicle unregistration for RegNo: {RegNo}",
                    normalizedRegNo);

                return new VehicleUnregisterResponse
                {
                    HttpCode = 500,
                    HttpStatus = "Internal Server Error",
                    StatusCode = 500,
                    Success = false,
                    Reason = "EXCEPTION",
                    Message = "Failed to update local database after unregistration."
                };
            }
        }

        // ==========================================
        // PRIVATE HELPER / REUSABLE METHODS
        // ==========================================

        private async Task<RhdVehicleDto> FetchAndValidateRhdVehicleAsync(string vehicleRegNo, int companyOid)
        {
            string normalizedRegNo = vehicleRegNo.Trim().ToUpper();
            var checkResult = await _rhdApiService.GetVehicleInformation(normalizedRegNo, companyOid);

            // ১. RHD API রেসপন্স সফল হয়েছে কিনা যাচাই
            if (!checkResult.Success || checkResult.Data == null)
            {
                throw new InvalidOperationException($"RHD Inquiry Failed: {checkResult.Message}");
            }

            var vehicleData = checkResult.Data;
            var walletInfo = vehicleData.Wallet;

            // ২. ওয়ালেট ইনফরমেশন যাচাই
            if (walletInfo != null)
            {
                // কেস ক: অন্য কোম্পানিতে (MFS/Bank) রেজিস্টার্ড থাকলে
                if (walletInfo.RegisteredToOtherCompany)
                {
                    string company = string.IsNullOrWhiteSpace(walletInfo.CompanyName)
                        ? "another provider"
                        : walletInfo.CompanyName;

                    throw new InvalidOperationException($"Vehicle {vehicleRegNo} already has an active wallet registered with {company}.");
                }

                // কেস খ: নিজের কোম্পানিতে (Sonali Bank) আগে থেকেই ওয়ালেট নম্বর থাকলে
                if (!string.IsNullOrWhiteSpace(walletInfo.WalletNumber))
                {
                    throw new InvalidOperationException($"Vehicle {vehicleRegNo} is already linked to wallet number: {walletInfo.WalletNumber}.");
                }

                // কেস গ: যদি Wallet অবজেক্ট থাকে এবং কোম্পানি নেম উপস্থিত থাকে (ডিফেন্সিভ চেক)
                if (!string.IsNullOrWhiteSpace(walletInfo.CompanyName))
                {
                    throw new InvalidOperationException($"Vehicle {vehicleRegNo} is already registered under {walletInfo.CompanyName}.");
                }
            }

            return vehicleData;
        }

        //private async Task<RhdVehicleDto> FetchAndValidateRhdVehicleAsync(string vehicleRegNo, int companyOid)
        //{
        //    var checkResult = await _rhdApiService.GetVehicleInformation(vehicleRegNo, companyOid);

        //    if (!checkResult.Success || checkResult.Data == null)
        //    {
        //        throw new InvalidOperationException($"RHD Inquiry Failed: {checkResult.Message}");
        //    }

        //    if (checkResult.Data.Wallet != null)
        //    {
        //        throw new InvalidOperationException($"Vehicle is already registered in RHD ETC System under {checkResult.Data.Wallet.CompanyName}");
        //    }

        //    return checkResult.Data;
        //}

        private async Task ConfirmRhdRegistrationAsync(string regNo, string mobileNo, string walletNo, int companyOid, string description)
        {
            var regiRequest = new VehicleRegistrationRequest
            {
                VehicleRegistrationNumber = regNo,
                CompanyOid = companyOid,
                MobileNumber = mobileNo,
                WalletNumber = walletNo,
                Description = description
            };

            var regiResult = await _rhdApiService.RegisterVehicle(regiRequest);
            if (!regiResult.Success)
            {
                throw new Exception($"RHD Remote Vehicle Registration Failed: {regiResult.Message}");
            }
        }

        private static Vehicle MapToVehicleInformation(
            string regNo,
            Guid walletId,
            RhdVehicleDto rhdData)
        {
            return new Vehicle
            {
                Id = Guid.NewGuid(),
                WalletId = walletId,
                VehicleRegistrationNumber = regNo.Trim().ToUpper(),
                // RHD থেকে কোনো ফিল্ড null আসলে সেফ ফলব্যাক বসবে
                ChassisNo = rhdData.ChassisNo ?? string.Empty,
                BrtaClass = rhdData.BrtaClass ?? string.Empty,
                RhdClass = rhdData.RhdClass ?? string.Empty,
                VehicleCC = rhdData.VehicleCC ?? string.Empty,
                // কালার নাল বা ফাঁকা আসলে "N/A" বা ডিফল্ট মান বসবে
                VehicleColour = string.IsNullOrWhiteSpace(rhdData.VehicleColour)? "N/A" : rhdData.VehicleColour,
                Status = VehicleStatus.Active,
                RegisterDate = DateTimeHelper.BdNow
            };
        }

        private async Task<Wallet> CreateWalletEntityAsync(Guid customerId, string mobileNo)
        {
            string newWalletNo;
            do
            {
                newWalletNo = WalletNumberGenerator.GenerateWalletNumber();
            }
            while (await _context.Wallets.AnyAsync(w => w.WalletNo == newWalletNo));

            var wallet = new Wallet
            {
                Id = Guid.NewGuid(),
                CustomerId = customerId,
                WalletNo = newWalletNo,
                MobileNo = mobileNo.Trim(),
                Balance = 0.00m,
                Currency = "BDT",
                Status = WalletStatus.Active, // Replaced "Active"
                CompanyName = "SONALI BANK PLC",
                Type = WalletType.Bank, // Replaced "BANK"
                CreatedAt = DateTimeHelper.BdNow,
                UpdatedAt = DateTimeHelper.BdNow
            };

            await _context.Wallets.AddAsync(wallet);
            return wallet;
        }

        private async Task ValidateMobileNumberAvailabilityAsync(string mobileNo)
        {

            string normalizedMobile = mobileNo.Trim();
            bool exists = await _context.Wallets.AnyAsync(w => w.MobileNo == normalizedMobile);

            if (exists)
            {
                throw new InvalidOperationException($"Mobile number {mobileNo} is already registered.");
            }
        }

        //private async Task ValidateLocalVehicleExistenceAsync(string vehicleRegNo)
        //{
        //    //bool exists = await _context.Vehicles.AnyAsync(v => v.VehicleRegistrationNumber == vehicleRegNo && v.Status == VehicleStatus.Active);
        //    bool exists = await _context.Vehicles.AnyAsync(v => v.VehicleRegistrationNumber == vehicleRegNo);
        //    if (exists)
        //    {
        //        throw new InvalidOperationException($"Vehicle registration number {vehicleRegNo} already exists in local DB.");
        //    }
        //}

        private async Task ValidateLocalVehicleExistenceAsync(string vehicleRegNo)
        {
            string normalizedRegNo = vehicleRegNo.Trim().ToUpper();

            bool exists = await _context.Vehicles.AnyAsync(v =>
                v.VehicleRegistrationNumber.ToUpper() == normalizedRegNo &&
                v.Status == VehicleStatus.Active);

            if (exists)
            {
                throw new InvalidOperationException($"Vehicle registration number {normalizedRegNo} is already active in local DB.");
            }
        }

        private async Task ProcessGlSettlementForUnregisterAsync(Wallet wallet)
        {
            if (wallet.Balance > 0)
            {
                _logger.LogInformation("Pending refund balance {Balance} BDT for Wallet {WalletNo} queued for GL settlement.",
                    wallet.Balance, wallet.WalletNo);
            }
            await Task.CompletedTask;
        }
    }
}