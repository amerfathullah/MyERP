using System;
using System.Collections.Generic;
using System.Linq;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Manufacturing.Entities;

/// <summary>
/// Workstation Type — a reusable operating-cost template shared by multiple Workstations
/// (e.g. "CNC Machine", "Assembly Line"). Assigning a Workstation Type to a Workstation
/// copies its cost breakdown down onto that Workstation (per ERPNext workstation.py
/// _set_data_based_on_workstation_type — a one-time copy, not a live binding).
/// Maps to ERPNext manufacturing/doctype/workstation_type.
/// </summary>
public class WorkstationType : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }

    public string Name { get; set; } = null!;
    public string? Description { get; set; }

    /// <summary>Auto-calculated: SUM of all cost component operating_cost.</summary>
    public decimal HourRate { get; private set; }

    private readonly List<WorkstationTypeCost> _costs = new();
    public IReadOnlyList<WorkstationTypeCost> Costs => _costs.AsReadOnly();

    protected WorkstationType() { }

    public WorkstationType(Guid id, string name, Guid? tenantId = null) : base(id)
    {
        Name = Check.NotNullOrWhiteSpace(name, nameof(name), 200).Trim();
        TenantId = tenantId;
    }

    public void SetName(string name)
    {
        Name = Check.NotNullOrWhiteSpace(name, nameof(name), 200).Trim();
    }

    /// <summary>
    /// Replaces the full cost-component breakdown and recalculates HourRate.
    /// Enforces ERPNext workstation_type.py validate_duplicate_operating_component() and set_hour_rate().
    /// </summary>
    public void ReplaceCosts(IEnumerable<(string Component, decimal OperatingCost)> rows)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var normalized = new List<(string Component, decimal OperatingCost)>();
        foreach (var row in rows)
        {
            var component = Check.NotNullOrWhiteSpace(row.Component, nameof(row.Component), 100).Trim();
            if (!seen.Add(component))
                throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                    .WithData("detail", $"Duplicate cost component: {component}");

            if (row.OperatingCost < 0)
                throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                    .WithData("field", nameof(row.OperatingCost));

            normalized.Add((component, row.OperatingCost));
        }

        _costs.Clear();
        foreach (var row in normalized)
            _costs.Add(new WorkstationTypeCost(Guid.NewGuid(), Id, row.Component, row.OperatingCost));
        RecalculateHourRate();
    }

    /// <summary>
    /// Builds a normalized component->cost map for matching linked Workstation cost snapshots
    /// per ERPNext workstation_type.py get_cost_map().
    /// </summary>
    public static Dictionary<string, decimal> BuildCostMap(IEnumerable<(string Component, decimal OperatingCost)> rows)
    {
        var map = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            if (!string.IsNullOrWhiteSpace(row.Component))
            {
                map[row.Component.Trim()] = row.OperatingCost;
            }
        }
        return map;
    }

    public static bool CostMapsEqual(IReadOnlyDictionary<string, decimal> left, IReadOnlyDictionary<string, decimal> right)
    {
        if (left.Count != right.Count)
            return false;

        foreach (var (key, value) in left)
        {
            if (!right.TryGetValue(key, out var other) || other != value)
                return false;
        }
        return true;
    }

    private void RecalculateHourRate()
    {
        HourRate = _costs.Sum(c => c.OperatingCost);
    }
}

public class WorkstationTypeCost : FullAuditedEntity<Guid>
{
    public Guid WorkstationTypeId { get; set; }
    public string OperatingComponent { get; set; } = null!;
    public decimal OperatingCost { get; set; }

    protected WorkstationTypeCost() { }
    public WorkstationTypeCost(Guid id, Guid workstationTypeId, string component, decimal cost) : base(id)
    {
        if (cost < 0)
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", nameof(cost));

        WorkstationTypeId = workstationTypeId;
        OperatingComponent = Check.NotNullOrWhiteSpace(component, nameof(component), 100).Trim();
        OperatingCost = cost;
    }
}
