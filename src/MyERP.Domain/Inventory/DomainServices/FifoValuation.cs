using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace MyERP.Inventory.DomainServices;

/// <summary>
/// FIFO/LIFO valuation queue. Maintains cost layers as a list of [qty, rate] bins.
/// Implements the exact ERPNext algorithm from stock/valuation.py.
/// </summary>
public class FifoValuation
{
    private const decimal NearZeroThreshold = 1e-7m;

    private readonly List<StockBin> _queue;
    private readonly bool _isLifo;

    public FifoValuation(List<StockBin>? existingQueue = null, bool isLifo = false)
    {
        _queue = existingQueue ?? new List<StockBin>();
        _isLifo = isLifo;
    }

    /// <summary>Total quantity across all bins.</summary>
    public decimal TotalQty => RoundNearZero(_queue.Sum(b => b.Qty));

    /// <summary>Total value across all bins.</summary>
    public decimal TotalValue => TotalQty == 0 ? 0 : RoundNearZero(_queue.Sum(b => b.Qty * b.Rate));

    /// <summary>Current valuation rate (weighted average of queue).</summary>
    public decimal ValuationRate => TotalQty > 0 ? TotalValue / TotalQty : 0;

    /// <summary>
    /// Adds stock to the queue. Handles merging, negative bin recovery.
    /// </summary>
    public void AddStock(decimal qty, decimal rate)
    {
        if (qty <= 0) return;

        if (_queue.Count == 0)
        {
            _queue.Add(new StockBin(qty, rate));
            return;
        }

        var lastBin = _queue[^1];

        if (lastBin.Qty < 0)
        {
            // Negative stock existed — recover
            var combined = lastBin.Qty + qty;
            if (combined > 0)
            {
                _queue[^1] = new StockBin(combined, rate);
            }
            else
            {
                _queue[^1] = new StockBin(combined, lastBin.Rate);
            }
        }
        else if (Math.Abs(lastBin.Rate - rate) < NearZeroThreshold)
        {
            // Same rate — merge into last bin
            _queue[^1] = new StockBin(lastBin.Qty + qty, rate);
        }
        else
        {
            // Different rate — new bin
            _queue.Add(new StockBin(qty, rate));
        }
    }

    /// <summary>
    /// Removes stock from the queue using FIFO (front) or LIFO (back) order.
    /// Returns consumed bins for valuation rate calculation.
    /// </summary>
    public List<StockBin> RemoveStock(decimal qty, decimal outgoingRate = 0, bool isReturnPurchaseEntry = false)
    {
        var consumedBins = new List<StockBin>();
        if (qty <= 0) return consumedBins;

        var remaining = qty;

        while (remaining > 0)
        {
            if (_queue.Count == 0)
            {
                // Going negative — create negative bin
                _queue.Add(new StockBin(-remaining, outgoingRate));
                consumedBins.Add(new StockBin(remaining, outgoingRate));
                break;
            }

            // FIFO: consume from front (index 0), LIFO: consume from back (last index)
            // Per ERPNext PR #68029 & commit 433707f5f4: both FIFO and LIFO match purchase return /
            // outgoing rates at database precision (9 decimals, commercial rounding) without mutating bin rates.
            int targetIndex;
            var matchingRate = RoundRateToDatabasePrecision(outgoingRate);
            if (_isLifo)
            {
                targetIndex = _queue.Count - 1;
                if (outgoingRate > 0 || isReturnPurchaseEntry)
                {
                    for (var idx = _queue.Count - 1; idx >= 0; idx--)
                    {
                        if (_queue[idx].Qty > 0 && RoundRateToDatabasePrecision(_queue[idx].Rate) == matchingRate)
                        {
                            targetIndex = idx;
                            break;
                        }
                    }
                }
            }
            else
            {
                // For FIFO: if outgoing rate > 0 or purchase return, try rate-matched consumption first
                targetIndex = 0;
                if (outgoingRate > 0 || isReturnPurchaseEntry)
                {
                    var matchIndex = _queue.FindIndex(b => b.Qty > 0 && RoundRateToDatabasePrecision(b.Rate) == matchingRate);
                    if (matchIndex >= 0)
                        targetIndex = matchIndex;
                }
            }

            var bin = _queue[targetIndex];

            if (bin.Qty <= 0)
            {
                // Skip empty/negative bins
                _queue.RemoveAt(targetIndex);
                continue;
            }

            if (remaining >= bin.Qty)
            {
                // Consume entire bin
                consumedBins.Add(new StockBin(bin.Qty, bin.Rate));
                remaining -= bin.Qty;
                _queue.RemoveAt(targetIndex);

                if (_queue.Count == 0 && remaining > 0)
                {
                    // Queue exhausted — go negative
                    var negRate = outgoingRate > 0 ? outgoingRate : bin.Rate;
                    _queue.Add(new StockBin(-remaining, negRate));
                    consumedBins.Add(new StockBin(remaining, negRate));
                    break;
                }
            }
            else
            {
                // Partial consumption
                consumedBins.Add(new StockBin(remaining, bin.Rate));
                _queue[targetIndex] = new StockBin(bin.Qty - remaining, bin.Rate);
                remaining = 0;
            }
        }

        return consumedBins;
    }

    /// <summary>
    /// Calculates the outgoing rate from consumed bins.
    /// </summary>
    public static decimal GetOutgoingRate(List<StockBin> consumedBins)
    {
        var totalQty = consumedBins.Sum(b => b.Qty);
        if (totalQty <= 0) return 0;
        return consumedBins.Sum(b => b.Qty * b.Rate) / totalQty;
    }

    /// <summary>Serializes the queue to JSON for SLE storage.</summary>
    public string Serialize()
    {
        var data = _queue.Select(b => new[] { b.Qty, b.Rate }).ToList();
        return JsonSerializer.Serialize(data);
    }

    /// <summary>
    /// Deserializes a queue from JSON stored in SLE.StockQueue.
    /// Per ERPNext PR #64102 (<c>stock_ledger_invariant_check.py</c>): treats null queue rates/quantities
    /// as <c>0</c> instead of failing deserialization.
    /// </summary>
    public static FifoValuation Deserialize(string? json, bool isLifo = false)
    {
        if (string.IsNullOrEmpty(json))
            return new FifoValuation(isLifo: isLifo);

        var data = JsonSerializer.Deserialize<List<decimal?[]>>(json) ?? new List<decimal?[]>();
        var bins = data
            .Where(arr => arr != null && arr.Length > 0)
            .Select(arr => new StockBin(arr[0] ?? 0m, arr.Length > 1 ? arr[1] ?? 0m : 0m))
            .ToList();
        return new FifoValuation(bins, isLifo);
    }

    /// <summary>
    /// Restates the rate of all bins in the queue to a new valuation rate without changing quantities.
    /// Used during rate revaluation adjustment entries (PR #59269).
    /// </summary>
    public void RestateRate(decimal newRate)
    {
        if (_queue.Count == 0) return;
        var totalQty = TotalQty;
        _queue.Clear();
        if (totalQty != 0)
        {
            _queue.Add(new StockBin(totalQty, newRate));
        }
    }

    /// <summary>
    /// Adjusts total queue valuation by <paramref name="valueDelta"/> without changing quantities
    /// (used for Landed Cost Voucher submission and cancellation). Distributes the per-unit delta
    /// evenly across positive-quantity bins and floors each bin's rate at zero (ERPNext PR #59291).
    /// </summary>
    public void AdjustValue(decimal valueDelta)
    {
        if (_queue.Count == 0 || valueDelta == 0m) return;

        var positiveQty = _queue.Where(b => b.Qty > 0m).Sum(b => b.Qty);
        if (positiveQty <= 0m) return;

        var perUnitDelta = valueDelta / positiveQty;
        for (var i = 0; i < _queue.Count; i++)
        {
            var bin = _queue[i];
            if (bin.Qty <= 0m) continue;
            var adjustedRate = Math.Max(0m, bin.Rate + perUnitDelta);
            _queue[i] = new StockBin(bin.Qty, adjustedRate);
        }
    }

    /// <summary>
    /// Rounds a rate to database precision (9 decimals, commercial rounding) to match bin rates without changing them
    /// per ERPNext commit 433707f5f4 (<c>round_rate</c> in <c>stock/valuation.py</c>).
    /// </summary>
    public static decimal RoundRateToDatabasePrecision(decimal rate)
        => Math.Round(rate, 9, MidpointRounding.AwayFromZero);

    private static decimal RoundNearZero(decimal value)
        => Math.Abs(value) < NearZeroThreshold ? 0 : value;
}

/// <summary>A single bin (cost layer) in the FIFO/LIFO queue.</summary>
public record struct StockBin(decimal Qty, decimal Rate);
