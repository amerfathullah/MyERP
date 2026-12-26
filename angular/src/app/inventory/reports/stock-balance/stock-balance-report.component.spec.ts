import { describe, it, expect } from 'vitest';
import { filterMovementRows, getStockMovementTone } from './stock-balance-report.component';
import type { StockBalanceReportRowDto } from '../../../proxy/inventory/models';

describe('StockBalanceReportComponent', () => {
  it('filters period stock movement rows by item code, name, or batch', () => {
    const rows: StockBalanceReportRowDto[] = [
      { itemCode: 'RM-01', itemName: 'Copper Coil', batchNo: 'BATCH-A', balanceQty: 20 },
      { itemCode: 'FG-02', itemName: 'Motor Unit', batchNo: 'BATCH-B', balanceQty: 5 },
    ];

    expect(filterMovementRows(rows, '')).toHaveLength(2);
    expect(filterMovementRows(rows, 'copper')).toHaveLength(1);
    expect(filterMovementRows(rows, 'batch-b')[0].itemCode).toBe('FG-02');
  });

  it('highlights in movement green and out movement red only when positive (PR #64836)', () => {
    expect(getStockMovementTone('in', 10)).toBe('text-success');
    expect(getStockMovementTone('out', 5)).toBe('text-danger');
    expect(getStockMovementTone('in', 0)).toBe('text-muted');
    expect(getStockMovementTone('out', 0)).toBe('text-muted');
    expect(getStockMovementTone('in', null)).toBe('text-muted');
    expect(getStockMovementTone('out', undefined)).toBe('text-muted');
  });
});
