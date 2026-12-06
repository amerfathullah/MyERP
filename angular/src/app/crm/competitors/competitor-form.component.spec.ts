import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { CompetitorFormComponent } from './competitor-form.component';
import { CompetitorService } from '../../proxy/crm/competitor.service';

describe('CompetitorFormComponent', () => {
  it('shows error toast when loading competitor fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const service = {
      get: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Competitor load failed' } } }))),
      create: vi.fn().mockReturnValue(of({})),
      update: vi.fn().mockReturnValue(of({})),
    };

    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: CompetitorService, useValue: service },
        { provide: ToasterService, useValue: toaster },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'comp-1' } } } },
      ],
    });

    const component = runInInjectionContext(injector, () => new CompetitorFormComponent());
    component.ngOnInit();

    expect(toaster.error).toHaveBeenCalledWith('Competitor load failed');
  });
});
