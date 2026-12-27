import type { PutawayAllocationResultDto } from '../../proxy/purchasing/models';

export interface PutawaySplit {
  /** Empty when no rule had space left for this part. */
  warehouseId: string;
  qty: number;
  rejectedQty: number;
}

/**
 * Parts one form row is cut into by its Putaway Rules, in allocation order. Returns none when no rule
 * placed any of it, so the row keeps the warehouse the user chose.
 */
export function putawaySplitsForRow(
  allocations: PutawayAllocationResultDto[] | null | undefined,
  rowIndex: number,
): PutawaySplit[] {
  const own = (allocations ?? []).filter(a => a.rowIndex === rowIndex);
  if (!own.some(a => !a.isUnallocated)) return [];
  return own.map(a => ({
    warehouseId: a.isUnallocated ? '' : (a.warehouseId ?? ''),
    qty: Number(a.qty ?? 0),
    rejectedQty: Number(a.rejectedQty ?? 0),
  }));
}
