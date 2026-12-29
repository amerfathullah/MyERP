using System;
using Volo.Abp.Domain.Entities.Auditing;

namespace MyERP.Inventory.Entities;

/// <summary>
/// Landed Cost Charge — individual charge line (freight, customs, insurance, etc.).
/// </summary>
public class LandedCostCharge : FullAuditedEntity<Guid>
{
    public Guid LandedCostVoucherId { get; set; }
    public string Description { get; set; } = null!;
    public Guid ExpenseAccountId { get; set; }

    /// <summary>Charge in <see cref="CurrencyCode"/>.</summary>
    public decimal Amount { get; set; }

    /// <summary>Currency of the charge account; empty means company currency.</summary>
    public string? CurrencyCode { get; set; }

    public decimal ExchangeRate { get; set; } = 1m;

    /// <summary>Charge in company currency: what is distributed and posted.</summary>
    public decimal BaseAmount => Math.Round(Amount * ExchangeRate, 2, MidpointRounding.AwayFromZero);

    public Guid? CostCenterId { get; set; }
    public Guid? ProjectId { get; set; }

    protected LandedCostCharge() { }

    public LandedCostCharge(Guid id, Guid landedCostVoucherId,
        string description, Guid expenseAccountId, decimal amount)
        : base(id)
    {
        LandedCostVoucherId = landedCostVoucherId;
        Description = description;
        ExpenseAccountId = expenseAccountId;
        Amount = amount;
    }
}
