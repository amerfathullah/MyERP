import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { BatchTraceabilityComponent } from './batch-traceability.component';
import { BatchService } from '../../../proxy/inventory/batch.service';

describe('BatchTraceabilityComponent error surfacing', () => {
  it('surfaces nested ABP error details on batch search and traceability load failures', () => {
    const toaster = { success: vi.fn(), warn: vi.fn(), error: vi.fn(), info: vi.fn() };
    const batchService = {
      getList: vi.fn()
        .mockReturnValueOnce(throwError(() => ({ error: { error: { data: { detail: 'Batch query forbidden' } } } })))
        .mockReturnValueOnce(of({ items: [{ id: 'batch-1' }] })),
      getTraceability: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { data: { detail: 'Batch ledger corrupted' } } } }))
      ),
    };

    const injector = Injector.create({
      providers: [
        { provide: BatchService, useValue: batchService },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new BatchTraceabilityComponent());
    comp.batchSearch = 'BATCH-001';

    comp.searchBatch();
    expect(toaster.error).toHaveBeenLastCalledWith('Batch query forbidden');
    expect(comp.isLoading()).toBe(false);

    comp.searchBatch();
    expect(toaster.error).toHaveBeenLastCalledWith('Batch ledger corrupted');
    expect(comp.isLoading()).toBe(false);
  });
});
