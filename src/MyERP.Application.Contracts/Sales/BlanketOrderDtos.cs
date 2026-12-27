using System;
using MyERP.Shared;
using Volo.Abp.Application.Dtos;

namespace MyERP.Sales;

public class BlanketOrderDto : EntityDto<Guid>
{
    public Guid CompanyId { get; set; }
    public string OrderNumber { get; set; } = null!;
    public string OrderType { get; set; } = null!;
    public Guid PartyId { get; set; }
    public string? PartyName { get; set; }
    public DateTime FromDate { get; set; }
    public DateTime ToDate { get; set; }
    public string Currency { get; set; } = "MYR";
    public decimal ExchangeRate { get; set; } = 1m;
    public int Status { get; set; }
    public BlanketOrderItemDto[] Items { get; set; } = [];
    public DateTime CreationTime { get; set; }
}

public class BlanketOrderItemDto
{
    public Guid Id { get; set; }
    public Guid ItemId { get; set; }
    public string? ItemName { get; set; }
    public string? PartyItemCode { get; set; }
    public string? StockUom { get; set; }
    public bool IsClosed { get; set; }
    public decimal Qty { get; set; }
    public decimal Rate { get; set; }
    public decimal BaseRate { get; set; }
    public decimal OrderedQty { get; set; }
    public decimal RemainingQty { get; set; }
}

public class CreateBlanketOrderDto
{
    public Guid CompanyId { get; set; }
    public string OrderType { get; set; } = "Selling";
    public Guid PartyId { get; set; }
    public string? PartyName { get; set; }
    public DateTime FromDate { get; set; }
    public DateTime ToDate { get; set; }
    public string? Currency { get; set; }
    public decimal ExchangeRate { get; set; }
    public CreateBlanketOrderItemDto[] Items { get; set; } = [];
}

public class UpdateBlanketOrderDto
{
    public string OrderType { get; set; } = "Selling";
    public Guid PartyId { get; set; }
    public string? PartyName { get; set; }
    public DateTime FromDate { get; set; }
    public DateTime ToDate { get; set; }
    public string? Currency { get; set; }
    public decimal ExchangeRate { get; set; }
    public CreateBlanketOrderItemDto[] Items { get; set; } = [];
}

public class CreateBlanketOrderItemDto
{
    public Guid ItemId { get; set; }
    public string? ItemName { get; set; }
    public string? StockUom { get; set; }
    public decimal Qty { get; set; }
    public decimal Rate { get; set; }
}

public class BlanketOrderLinkedOrderDto
{
    public Guid Id { get; set; }
    public string OrderNumber { get; set; } = null!;
    public string OrderType { get; set; } = "SalesOrder";
    public DateTime OrderDate { get; set; }
    public decimal GrandTotal { get; set; }
    public int Status { get; set; }
    public decimal BlanketQty { get; set; }
}

public class CreatedBlanketChildOrderDto
{
    public Guid OrderId { get; set; }
    public string OrderNumber { get; set; } = null!;
    public string OrderType { get; set; } = "SalesOrder";
    public int ItemCount { get; set; }
    public decimal GrandTotal { get; set; }
}

/// <summary>
/// Filter input for querying active party-scoped Blanket Orders on transaction rows
/// (ERPNext queries.get_blanket_orders parity: Selling/Purchasing + party/Lead/Prospect + date + item).
/// </summary>
public class GetActiveBlanketOrdersInput
{
    public Guid CompanyId { get; set; }
    public string OrderType { get; set; } = "Selling";
    public Guid? PartyId { get; set; }
    public Guid? LeadId { get; set; }
    public Guid? ProspectId { get; set; }
    public Guid? ItemId { get; set; }
    public DateTime? TransactionDate { get; set; }
    public string? Currency { get; set; }
    /// <summary>Optional search text matching Blanket Order number (ERPNext PR #67986).</summary>
    public string? Filter { get; set; }
    /// <summary>Optional pagination offset (ERPNext PR #67986: limit_start).</summary>
    public int SkipCount { get; set; }
    /// <summary>Optional pagination page size (ERPNext PR #67986: limit_page_length).</summary>
    public int? MaxResultCount { get; set; }
}
