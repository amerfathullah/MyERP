using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using Volo.Abp.Application.Dtos;

namespace MyERP.Accounting;

public class ExchangeRateRevaluationDto : EntityDto<Guid>
{
    public Guid CompanyId { get; set; }
    public DateTime PostingDate { get; set; }
    public decimal RoundingLossAllowance { get; set; }
    public decimal GainLossBooked { get; set; }
    public decimal GainLossUnbooked { get; set; }
    public decimal TotalGainLoss { get; set; }
    public string CompanyCurrency { get; set; } = null!;

    public ExchangeRateRevaluationStatus Status { get; set; }

    public int EntryCount { get; set; }

    /// <summary>True when every journal this revaluation needs exists (draft or posted).</summary>
    public bool JournalsCreated { get; set; }

    /// <summary>True when every journal this revaluation needs is posted.</summary>
    public bool JournalsPosted { get; set; }

    /// <summary>True when a reversal of its journals is posted.</summary>
    public bool ReversalsPosted { get; set; }
}

public class ExchangeRateRevaluationDetailDto : ExchangeRateRevaluationDto
{
    public Guid UnrealizedAccountId { get; set; }
    public string? UnrealizedAccountName { get; set; }
    public List<RevaluationAccountDto> Accounts { get; set; } = new();
    public List<RevaluationJournalDto> Journals { get; set; } = new();
}

/// <summary>One account (and party) balance of a revaluation, or of its preview.</summary>
public class RevaluationAccountDto
{
    public Guid AccountId { get; set; }
    public string? AccountName { get; set; }
    public string AccountCurrency { get; set; } = null!;
    public string? PartyType { get; set; }
    public Guid? PartyId { get; set; }
    public string? PartyName { get; set; }
    public decimal BalanceInAccountCurrency { get; set; }
    public decimal BalanceInCompanyCurrency { get; set; }
    public decimal CurrentExchangeRate { get; set; }
    public decimal NewExchangeRate { get; set; }
    public decimal NewBalanceInAccountCurrency { get; set; }
    public decimal NewBalanceInCompanyCurrency { get; set; }
    public bool ZeroBalance { get; set; }
    public decimal GainLoss { get; set; }
}

public class RevaluationJournalDto
{
    public Guid Id { get; set; }
    public string? EntryNumber { get; set; }
    public DateTime PostingDate { get; set; }
    public Core.DocumentStatus Status { get; set; }
    public JournalEntryVoucherType VoucherType { get; set; }
    public decimal TotalDebit { get; set; }
    public bool IsReversal { get; set; }
}

public class GetExchangeRateRevaluationListDto : PagedResultRequestDto
{
    [Required]
    public Guid CompanyId { get; set; }

    public ExchangeRateRevaluationStatus? Status { get; set; }
}

public class CreateRevaluationDto
{
    [Required]
    public Guid CompanyId { get; set; }

    [Required]
    public DateTime PostingDate { get; set; }

    /// <summary>Balances up to this amount count as zero. At least 0 and below 1.</summary>
    [Range(0, 0.99)]
    public decimal RoundingLossAllowance { get; set; } = 0.05m;

    /// <summary>New exchange rates the user changed. Other rows use the rate of the posting date.</summary>
    public List<RevaluationRateDto> Rates { get; set; } = new();
}

public class RevaluationRateDto
{
    public Guid AccountId { get; set; }
    public Guid? PartyId { get; set; }
    public decimal NewExchangeRate { get; set; }
}
