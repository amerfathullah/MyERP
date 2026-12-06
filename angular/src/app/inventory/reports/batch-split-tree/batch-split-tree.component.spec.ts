import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { BatchSplitTreeComponent } from './batch-split-tree.component';
import { BatchService } from '../../../proxy/inventory/batch.service';
import { ItemService } from '../../../proxy/inventory/item.service';

describe('BatchSplitTreeComponent', () => {
  it('surfaces toaster error when item dropdown or tree load fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: BatchService, useValue: { getBatchSplitTree: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Tree load failed' } } }))) } },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Items load failed' } } }))) } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new BatchSplitTreeComponent());
    comp.ngOnInit();

    expect(toaster.error).toHaveBeenCalledWith('Items load failed');
    expect(toaster.error).toHaveBeenCalledWith('Tree load failed');
    expect(comp.isLoading()).toBe(false);
  });

  it('flattens tree nodes and computes root and child counts', () => {
    const injector = Injector.create({
      providers: [
        {
          provide: BatchService,
          useValue: {
            getBatchSplitTree: vi.fn().mockReturnValue(
              of([
                {
                  batchId: 'b1',
                  batchNo: 'B-ROOT',
                  indent: 0,
                  itemCode: 'ITM-1',
                  itemName: 'Item 1',
                  batchQty: 10,
                  children: [{ batchId: 'b2', batchNo: 'B-CHILD', indent: 1, itemCode: 'ITM-1', itemName: 'Item 1', batchQty: 4 }],
                },
              ]),
            ),
          },
        },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ToasterService, useValue: { error: vi.fn(), success: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new BatchSplitTreeComponent());
    comp.ngOnInit();

    expect(comp.rootCount()).toBe(1);
    expect(comp.childCount()).toBe(1);
    expect(comp.flatNodes()).toHaveLength(2);
  });
});
