import { Injector, runInInjectionContext } from '@angular/core';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { MarketSegmentListComponent } from './market-segment-list.component';
import { MarketSegmentService } from '../../proxy/crm/market-segment.service';

describe('MarketSegmentListComponent', () => {
  it('shows error toast when loading market segments fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const service = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Market segments load failed' } } }))),
      delete: vi.fn(),
    };

    const injector = Injector.create({
      providers: [
        { provide: MarketSegmentService, useValue: service },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const component = runInInjectionContext(injector, () => new MarketSegmentListComponent());
    component.load();

    expect(toaster.error).toHaveBeenCalledWith('Market segments load failed');
  });
});
