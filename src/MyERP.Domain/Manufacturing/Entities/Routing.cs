using System;
using System.Collections.Generic;
using System.Linq;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Manufacturing.Entities;

/// <summary>
/// Routing — a sequence of operations applied to a BOM.
/// Sequence IDs must be monotonically increasing.
/// Maps to ERPNext manufacturing/doctype/routing.
/// </summary>
public class Routing : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }

    public string Name { get; set; } = null!;
    public bool IsDisabled { get; set; }

    private readonly List<RoutingOperation> _operations = new();
    public IReadOnlyList<RoutingOperation> Operations => _operations.AsReadOnly();

    protected Routing() { }

    public Routing(Guid id, string name, Guid? tenantId = null) : base(id)
    {
        Name = Check.NotNullOrWhiteSpace(name, nameof(name), 200).Trim();
        TenantId = tenantId;
    }

    public void SetName(string name)
    {
        Name = Check.NotNullOrWhiteSpace(name, nameof(name), 200).Trim();
    }

    public void AddOperation(Guid operationId, int sequenceId, decimal timeInMins,
        Guid? workstationId = null, string? description = null,
        bool batchSplit = false, decimal? weightPerPiece = null)
    {
        ValidateOperationInputs(operationId, timeInMins, weightPerPiece);

        var lastSequence = _operations.Count > 0 ? _operations.Max(o => o.SequenceId) : 0;
        var resolvedSequenceId = ResolveSequenceId(sequenceId, lastSequence);

        _operations.Add(new RoutingOperation(Guid.NewGuid(), Id, operationId,
            resolvedSequenceId, timeInMins, workstationId, description, batchSplit, weightPerPiece));
    }

    public decimal GetTotalOperatingCost()
    {
        return _operations.Sum(o => o.OperatingCost);
    }

    /// <summary>Replaces the full operations list (used by Update).</summary>
    public void ReplaceOperations(IEnumerable<(Guid OperationId, int SequenceId, decimal TimeInMins, Guid? WorkstationId, string? Description, bool BatchSplit, decimal? WeightPerPiece)> rows)
    {
        var list = rows.ToList();
        var validated = new List<(Guid OperationId, int SequenceId, decimal TimeInMins, Guid? WorkstationId, string? Description, bool BatchSplit, decimal? WeightPerPiece)>(list.Count);
        var lastSequence = 0;
        foreach (var row in list)
        {
            ValidateOperationInputs(row.OperationId, row.TimeInMins, row.WeightPerPiece);
            var resolvedSequenceId = ResolveSequenceId(row.SequenceId, lastSequence);
            validated.Add((row.OperationId, resolvedSequenceId, row.TimeInMins, row.WorkstationId, row.Description, row.BatchSplit, row.WeightPerPiece));
            lastSequence = resolvedSequenceId;
        }

        _operations.Clear();
        foreach (var row in validated)
        {
            _operations.Add(new RoutingOperation(Guid.NewGuid(), Id, row.OperationId,
                row.SequenceId, row.TimeInMins, row.WorkstationId, row.Description, row.BatchSplit, row.WeightPerPiece));
        }
    }

    private static void ValidateOperationInputs(Guid operationId, decimal timeInMins, decimal? weightPerPiece)
    {
        if (operationId == Guid.Empty)
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("field", nameof(RoutingOperation.OperationId))
                .WithData("detail", "Operation is required for each routing row.");

        if (timeInMins < 0)
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", nameof(RoutingOperation.TimeInMins));

        if (weightPerPiece.HasValue && weightPerPiece.Value < 0)
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", nameof(RoutingOperation.WeightPerPiece));
    }

    /// <summary>
    /// Enforces ERPNext routing.py set_routing_id(): auto-assigns lastSequence + 1 when sequenceId &lt;= 0,
    /// otherwise rejects any sequenceId less than the previous row's sequenceId.
    /// </summary>
    private static int ResolveSequenceId(int sequenceId, int lastSequence)
    {
        if (sequenceId <= 0)
            return lastSequence + 1;

        if (lastSequence > 0 && sequenceId < lastSequence)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", $"Routing sequence_id {sequenceId} cannot be less than previous sequence_id {lastSequence}");

        return sequenceId;
    }

    public void ReplaceOperations(IEnumerable<(Guid OperationId, int SequenceId, decimal TimeInMins, Guid? WorkstationId, string? Description)> rows)
    {
        ReplaceOperations(rows.Select(r => (r.OperationId, r.SequenceId, r.TimeInMins, r.WorkstationId, r.Description, false, (decimal?)null)));
    }
}

public class RoutingOperation : FullAuditedEntity<Guid>
{
    public Guid RoutingId { get; set; }
    public Guid OperationId { get; set; }
    public int SequenceId { get; set; }
    public decimal TimeInMins { get; set; }
    public Guid? WorkstationId { get; set; }
    public string? Description { get; set; }

    /// <summary>Auto-calculated: hour_rate × (time_in_mins / 60).</summary>
    public decimal OperatingCost { get; set; }

    /// <summary>Workstation hour rate (from Workstation or WorkstationType).</summary>
    public decimal HourRate { get; set; }

    public bool IsFixedTime { get; set; }

    /// <summary>
    /// Batch size for splitting Work Order into multiple Job Cards.
    /// 0 = no splitting (one JC per operation for full WO qty).
    /// </summary>
    public decimal BatchSize { get; set; }

    /// <summary>
    /// On completion of the Job Card, split the consumed batch into one child batch per finished piece.
    /// Maps to ERPNext manufacturing/doctype/routing (batch_split).
    /// </summary>
    public bool BatchSplit { get; set; }

    /// <summary>
    /// Weight per piece when batch splitting is enabled. Non-negative.
    /// Maps to ERPNext manufacturing/doctype/routing (weight_per_piece).
    /// </summary>
    public decimal? WeightPerPiece { get; set; }

    protected RoutingOperation() { }

    public RoutingOperation(Guid id, Guid routingId, Guid operationId,
        int sequenceId, decimal timeInMins, Guid? workstationId, string? description,
        bool batchSplit = false, decimal? weightPerPiece = null) : base(id)
    {
        RoutingId = routingId;
        OperationId = operationId;
        SequenceId = sequenceId;
        TimeInMins = timeInMins;
        WorkstationId = workstationId;
        Description = description;
        BatchSplit = batchSplit;
        WeightPerPiece = weightPerPiece;
        OperatingCost = 0; // Calculated when hour_rate is resolved
    }

    public void CalculateCost(decimal hourRate)
    {
        HourRate = hourRate;
        OperatingCost = hourRate * TimeInMins / 60m;
    }
}
