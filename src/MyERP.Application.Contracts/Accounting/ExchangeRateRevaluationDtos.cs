using System;
using System.Collections.Generic;
using MyERP.Core;
using Volo.Abp.Application.Dtos;

namespace MyERP.Accounting;

public class ExchangeRateRevaluationDto : EntityDto<Guid>
{
    public Guid CompanyId { get; set; }
    public string? EntryNumber { get; set; }
    public DateTime PostingDate { get; set; }
    public DocumentStatus Status { get; set; }
    public JournalEntryVoucherType VoucherType { get; set; }
    public decimal TotalGainLoss { get; set; }
    public int EntryCount { get; set; }
    public Guid? ZeroBalanceJournalEntryId { get; set; }
    public string? ZeroBalanceEntryNumber { get; set; }
    public Guid? ReversalJournalEntryId { get; set; }
    public string? ReversalEntryNumber { get; set; }
    public DocumentStatus? ReversalStatus { get; set; }
}

public class EligibleAccountDto
{
    public Guid AccountId { get; set; }
    public string? AccountCode { get; set; }
    public string AccountName { get; set; } = null!;
    public string AccountCurrency { get; set; } = null!;
    public string? PartyType { get; set; }
    public Guid? PartyId { get; set; }
    public string? PartyName { get; set; }
    public decimal BalanceInAccountCurrency { get; set; }
    public decimal CurrentExchangeRate { get; set; }
    public decimal NewExchangeRate { get; set; }
    public decimal BalanceInCompanyCurrency { get; set; }
    public decimal NewBalanceInCompanyCurrency { get; set; }
    public decimal GainLoss { get; set; }
    public bool ZeroBalance { get; set; }
}

public class RevaluationRateOverrideDto
{
    public Guid AccountId { get; set; }
    public string? PartyType { get; set; }
    public Guid? PartyId { get; set; }
    public decimal NewExchangeRate { get; set; }
}

public class CreateRevaluationDto
{
    public Guid CompanyId { get; set; }
    public DateTime PostingDate { get; set; }
    public decimal RoundingLossAllowance { get; set; } = 0.05m;
    public List<RevaluationRateOverrideDto>? RateOverrides { get; set; }
}
