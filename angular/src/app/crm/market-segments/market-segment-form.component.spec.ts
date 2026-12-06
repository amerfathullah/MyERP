import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { MarketSegmentFormComponent } from './market-segment-form.component';
import { MarketSegmentService } from '../../proxy/crm/market-segment.service';

describe('MarketSegmentFormComponent', () => {
  it('shows error toast when loading market segment fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const service = {
      get: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Market segment load failed' } } }))),
      create: vi.fn().mockReturnValue(of({})),
      update: vi.fn().mockReturnValue(of({})),
    };

    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: MarketSegmentService, useValue: service },
        { provide: ToasterService, useValue: toaster },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'seg-1' } } } },
      ],
    });

    const component = runInInjectionContext(injector, () => new MarketSegmentFormComponent());
    component.ngOnInit();

    expect(toaster.error).toHaveBeenCalledWith('Market segment load failed');
  });
});
