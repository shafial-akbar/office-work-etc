using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ETCGatewayAPI.Migrations
{
    /// <inheritdoc />
    public partial class AddDeductAndReverseTollFunctions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // 1. fn_deducttoll ফাংশন তৈরি/আপডেট
            migrationBuilder.Sql("""
                CREATE OR REPLACE FUNCTION public.fn_deducttoll(
                    p_partner_id character varying,
                    p_partner_txn_id character varying,
                    p_partner_txn_date timestamp without time zone,
                    p_source_account_no character varying,
                    p_transaction_amount numeric,
                    p_ref_no1 character varying,
                    p_ref_no2 character varying,
                    p_ref_no3 character varying,
                    p_ref_no4 character varying,
                    p_ref_no5 character varying,
                    p_bank_txn_id character varying,
                    p_bank_txn_date timestamp without time zone
                )
                RETURNS TABLE(
                    http_code integer,
                    status_message character varying,
                    bank_txn_id character varying,
                    balance_before numeric,
                    balance_after numeric
                )
                LANGUAGE plpgsql
                AS $function$
                DECLARE
                    v_wallet_id UUID;
                    v_current_balance DECIMAL;
                    v_new_balance DECIMAL;
                    v_existing_id UUID;
                BEGIN
                    -- ১. ডুপ্লিকেট ট্রানজেকশন চেক (স্পেস মুক্ত তুলনা)
                    SELECT "Id" INTO v_existing_id
                    FROM "TBL_DoTransactions"
                    WHERE "PartnerTxnId" = p_partner_txn_id 
                      AND TRIM("PartnerId") = TRIM(p_partner_id)
                    LIMIT 1;

                    IF FOUND THEN
                        RETURN QUERY SELECT 409, 'Duplicate transaction reference (PartnerTxnId already exists).'::VARCHAR, ''::VARCHAR, 0::DECIMAL, 0::DECIMAL;
                        RETURN;
                    END IF;

                    -- ২. ওয়ালেট অনুসন্ধান এবং রো লক (FOR UPDATE)
                    SELECT "Id", "Balance" INTO v_wallet_id, v_current_balance
                    FROM "TBL_Wallets"
                    WHERE TRIM("WalletNo") = TRIM(p_partner_id) 
                      AND "Status" = 'Active'
                    FOR UPDATE;

                    IF NOT FOUND THEN
                        RETURN QUERY SELECT 404, 'Active wallet not found.'::VARCHAR, ''::VARCHAR, 0::DECIMAL, 0::DECIMAL;
                        RETURN;
                    END IF;

                    -- ৩. পর্যাপ্ত ব্যালেন্স যাচাই
                    IF v_current_balance < p_transaction_amount THEN
                        RETURN QUERY SELECT 400, 'Insufficient balance in wallet.'::VARCHAR, ''::VARCHAR, v_current_balance, v_current_balance;
                        RETURN;
                    END IF;

                    -- ৪. ব্যালেন্স কর্তন হিসাব ও আপডেট (TBL_Wallets)
                    v_new_balance := v_current_balance - p_transaction_amount;
                    
                    UPDATE "TBL_Wallets"
                    SET "Balance" = v_new_balance,
                        "UpdatedAt" = p_bank_txn_date
                    WHERE "Id" = v_wallet_id;

                    -- ৫. ট্রানজেকশন রেকর্ড সংরক্ষণ (TBL_DoTransactions)
                    INSERT INTO "TBL_DoTransactions" (
                        "Id",
                        "WalletId",
                        "PartnerId",
                        "PartnerTxnId",
                        "PartnerTransactionDate",
                        "SourceAccountNo",
                        "TransactionAmount",
                        "RefNo1",
                        "RefNo2",
                        "RefNo3",
                        "RefNo4",
                        "RefNo5",
                        "TranMode",
                        "BankTxnId",
                        "BankTxnDate",
                        "TranStatus",
                        "SettlStatus",
                        "ResponseCode",
                        "ResponseMessage",
                        "SourceChannel"
                    )
                    VALUES (
                        gen_random_uuid(),
                        v_wallet_id,
                        p_partner_id,
                        p_partner_txn_id,
                        p_partner_txn_date,
                        p_source_account_no,
                        p_transaction_amount,
                        p_ref_no1,
                        p_ref_no2,
                        p_ref_no3,
                        p_ref_no4,
                        p_ref_no5,
                        'Debit',             -- Constants.TranMode.Debit
                        p_bank_txn_id,
                        p_bank_txn_date,
                        'Success',           -- Constants.TranStatus.Success (পূর্বে ভুলভাবে '1' ছিল)
                        'Pending',           -- Constants.SettlementStatus.Pending (পূর্বে ভুলভাবে '0' ছিল)
                        '200',
                        'Success',
                        COALESCE(p_ref_no5, '') -- NOT NULL কনস্ট্রেইন্ট বজায় রাখার জন্য
                    );

                    RETURN QUERY SELECT 200, 'Toll amount deducted successfully.'::VARCHAR, p_bank_txn_id, v_current_balance, v_new_balance;
                END;
                $function$;
                """);

            // 2. fn_reversetoll ফাংশন তৈরি/আপডেট
            migrationBuilder.Sql("""
                CREATE OR REPLACE FUNCTION public.fn_reversetoll(
                    p_partner_id character varying,
                    p_partner_txn_id character varying,
                    p_transaction_amount numeric,
                    p_bank_txn_id character varying,
                    p_bank_txn_date timestamp without time zone
                )
                RETURNS TABLE(
                    http_code integer,
                    status_message character varying,
                    bank_txn_id character varying,
                    balance_before numeric,
                    balance_after numeric
                )
                LANGUAGE plpgsql
                AS $function$
                DECLARE
                    v_original_id UUID;
                    v_original_bank_txn_id VARCHAR;
                    v_original_amount NUMERIC;
                    v_original_tran_status VARCHAR;
                    v_original_settl_status VARCHAR;
                    v_source_account_no VARCHAR;
                    v_source_channel VARCHAR;
                    v_ref_no1 VARCHAR;
                    v_wallet_id UUID;
                    v_current_balance NUMERIC;
                    v_new_balance NUMERIC;
                    v_already_reversed_id UUID;
                BEGIN
                    -- ১. ডুপ্লিকেট রিভার্সাল চেক (ইতিমধ্যে রিভার্সাল ট্রানজেকশন তৈরি হয়েছে কিনা)
                    SELECT "Id" INTO v_already_reversed_id
                    FROM "TBL_DoTransactions"
                    WHERE "PartnerTxnId" = (p_partner_txn_id || '_REV') 
                      AND TRIM("PartnerId") = TRIM(p_partner_id)
                    LIMIT 1;

                    IF FOUND THEN
                        RETURN QUERY SELECT 409, 'Transaction has already been reversed.'::VARCHAR, ''::VARCHAR, 0::DECIMAL, 0::DECIMAL;
                        RETURN;
                    END IF;

                    -- ২. মূল ট্রানজেকশনটি খুঁজে বের করা এবং রো লক (FOR UPDATE)
                    SELECT "Id", "WalletId", "BankTxnId", "TransactionAmount", "TranStatus", "SettlStatus", 
                           COALESCE("SourceAccountNo", ''), COALESCE("SourceChannel", ''), COALESCE("RefNo1", '')
                    INTO v_original_id, v_wallet_id, v_original_bank_txn_id, v_original_amount, v_original_tran_status, v_original_settl_status,
                         v_source_account_no, v_source_channel, v_ref_no1
                    FROM "TBL_DoTransactions"
                    WHERE "PartnerTxnId" = p_partner_txn_id 
                      AND TRIM("PartnerId") = TRIM(p_partner_id)
                    FOR UPDATE;

                    IF NOT FOUND THEN
                        RETURN QUERY SELECT 404, 'Original transaction not found to reverse.'::VARCHAR, ''::VARCHAR, 0::DECIMAL, 0::DECIMAL;
                        RETURN;
                    END IF;

                    -- ৩. মূল ট্রানজেকশনটি ইতোমধ্যে রিভার্সড কিনা চেক
                    IF v_original_tran_status = 'Reversed' THEN
                        RETURN QUERY SELECT 409, 'Transaction has already been reversed.'::VARCHAR, ''::VARCHAR, 0::DECIMAL, 0::DECIMAL;
                        RETURN;
                    END IF;

                    -- ৪. মূল ট্রানজেকশনটি Success স্ট্যাটাসে আছে কিনা তা যাচাই
                    IF v_original_tran_status != 'Success' THEN
                        RETURN QUERY SELECT 400, 'Only successful transactions can be reversed.'::VARCHAR, ''::VARCHAR, 0::DECIMAL, 0::DECIMAL;
                        RETURN;
                    END IF;

                    -- ৫. ট্রানজেকশনের অ্যামাউন্ট মিলছে কিনা যাচাই
                    IF v_original_amount != p_transaction_amount THEN
                        RETURN QUERY SELECT 400, 'Transaction amount mismatch.'::VARCHAR, ''::VARCHAR, 0::DECIMAL, 0::DECIMAL;
                        RETURN;
                    END IF;

                    -- ৬. ট্রানজেকশনটি ইতোমধ্যে EOD Settlement-এ চলে গেছে কিনা তা যাচাই
                    IF v_original_settl_status IN ('Settled', 'Processing') THEN
                        RETURN QUERY SELECT 400, 'Cannot reverse a transaction that has already been settled or is in processing.'::VARCHAR, ''::VARCHAR, 0::DECIMAL, 0::DECIMAL;
                        RETURN;
                    END IF;

                    -- ৭. ওয়ালেট সক্রিয়তা চেক এবং রো লক (FOR UPDATE)
                    SELECT "Id", "Balance" INTO v_wallet_id, v_current_balance
                    FROM "TBL_Wallets"
                    WHERE TRIM("WalletNo") = TRIM(p_partner_id) 
                      AND "Status" = 'Active'
                    FOR UPDATE;

                    IF NOT FOUND THEN
                        RETURN QUERY SELECT 404, 'Active wallet not found.'::VARCHAR, ''::VARCHAR, 0::DECIMAL, 0::DECIMAL;
                        RETURN;
                    END IF;

                    -- ৮. মূল ট্রানজেকশনটির স্ট্যাটাস 'Reversed' এ আপডেট করা
                    UPDATE "TBL_DoTransactions"
                    SET "TranStatus" = 'Reversed',
                        "SettlStatus" = 'Reversed',
                        "ResponseMessage" = 'Transaction Reversed'
                    WHERE "Id" = v_original_id;

                    -- ৯. ওয়ালেটে ব্যালেন্স রিফান্ড/ক্রেডিট
                    v_new_balance := v_current_balance + p_transaction_amount;

                    UPDATE "TBL_Wallets"
                    SET "Balance" = v_new_balance,
                        "UpdatedAt" = p_bank_txn_date
                    WHERE "Id" = v_wallet_id;

                    -- ১০. TBL_DoTransactions টেবিলে নতুন Credit Reversal রেকর্ড ইনসার্ট করা
                    INSERT INTO "TBL_DoTransactions" (
                        "Id",
                        "WalletId",
                        "PartnerId",
                        "PartnerTxnId",
                        "PartnerTransactionDate",
                        "SourceAccountNo",
                        "TransactionAmount",
                        "TranMode",
                        "BankTxnId",
                        "BankTxnDate",
                        "TranStatus",
                        "SettlStatus",
                        "ResponseCode",
                        "ResponseMessage",
                        "SourceChannel",
                        "OriginalBankTxnId",
                        "RefNo1"
                    )
                    VALUES (
                        gen_random_uuid(),
                        v_wallet_id,
                        p_partner_id,
                        p_partner_txn_id || '_REV',
                        p_bank_txn_date,
                        v_source_account_no,
                        p_transaction_amount,
                        'Credit',
                        p_bank_txn_id,
                        p_bank_txn_date,
                        'Success',
                        'Settled',
                        '200',
                        'Toll Reversal Credit',
                        v_source_channel,
                        v_original_bank_txn_id,
                        v_ref_no1
                    );

                    RETURN QUERY SELECT 200, 'Transaction reversed and balance refunded successfully.'::VARCHAR, p_bank_txn_id, v_current_balance, v_new_balance;
                END;
                $function$;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP FUNCTION IF EXISTS public.fn_deducttoll(varchar, varchar, timestamp, varchar, numeric, varchar, varchar, varchar, varchar, varchar, varchar, timestamp);
                """);

            migrationBuilder.Sql("""
                DROP FUNCTION IF EXISTS public.fn_reversetoll(varchar, varchar, numeric, varchar, timestamp);
                """);
        }
    }
}