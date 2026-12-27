import { describe, expect, it } from 'vitest';
import { putawaySplitsForRow } from './putaway.util';

describe('putawaySplitsForRow', () => {
  const allocations = [
    { rowIndex: 0, warehouseId: 'a', qty: 2, rejectedQty: 1, isUnallocated: false },
    { rowIndex: 0, warehouseId: '00000000-0000-0000-0000-000000000000', qty: 1, rejectedQty: 0, isUnallocated: true },
    { rowIndex: 1, warehouseId: '00000000-0000-0000-0000-000000000000', qty: 5, rejectedQty: 0, isUnallocated: true },
  ];

  it('returns the parts of its own row and blanks the warehouse of the part without space', () => {
    expect(putawaySplitsForRow(allocations, 0)).toEqual([
      { warehouseId: 'a', qty: 2, rejectedQty: 1 },
      { warehouseId: '', qty: 1, rejectedQty: 0 },
    ]);
  });

  it('returns nothing for a row no rule placed, so it keeps its warehouse', () => {
    expect(putawaySplitsForRow(allocations, 1)).toEqual([]);
    expect(putawaySplitsForRow(allocations, -1)).toEqual([]);
    expect(putawaySplitsForRow(undefined, 0)).toEqual([]);
  });
});
