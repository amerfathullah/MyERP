import { describe, it, expect, vi, beforeEach } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { AutomationRuleFormComponent } from './automation-rule-form.component';
import { AutomationRuleService } from '../../proxy/automation/automation-rule.service';

describe('AutomationRuleFormComponent', () => {
  let serviceMock: any;
  let routerMock: any;
  let toasterMock: any;

  function createComponent(routeId: string | null = null): AutomationRuleFormComponent {
    const routeMock = {
      snapshot: {
        paramMap: {
          get: (key: string) => (key === 'id' ? routeId : null),
        },
      },
    };
    const injector = Injector.create({
      providers: [
        FormBuilder,
        { provide: ActivatedRoute, useValue: routeMock },
        { provide: Router, useValue: routerMock },
        { provide: AutomationRuleService, useValue: serviceMock },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });
    return runInInjectionContext(injector, () => new AutomationRuleFormComponent());
  }

  beforeEach(() => {
    serviceMock = {
      get: vi.fn().mockReturnValue(of({
        id: 'r-1',
        name: 'Auto LHDN',
        description: 'Submit posted SI',
        trigger: 2,
        documentType: 'SalesInvoice',
        conditionExpression: 'GrandTotal > 0',
        action: 2,
        actionConfig: '{"retry":true}',
        isActive: true,
        priority: 10,
      })),
      create: vi.fn().mockReturnValue(of({ id: 'r-new' })),
      update: vi.fn().mockReturnValue(of({ id: 'r-1' })),
    };
    routerMock = { navigate: vi.fn() };
    toasterMock = { error: vi.fn() };
  });

  it('uses localized label keys for triggers, actions, and document types', () => {
    const comp = createComponent();
    expect(comp.triggers.every(t => t.labelKey.startsWith('::'))).toBe(true);
    expect(comp.actions.every(a => a.labelKey.startsWith('::'))).toBe(true);
    expect(comp.documentTypes.every(d => d.labelKey.startsWith('::'))).toBe(true);
  });

  it('creates a new automation rule with bound form values', () => {
    const comp = createComponent();
    comp.ngOnInit();
    comp.form.patchValue({
      name: 'Notify Overdue',
      trigger: 6,
      documentType: 'SalesInvoice',
      action: 0,
      priority: 5,
    });

    comp.save();

    expect(serviceMock.create).toHaveBeenCalledWith(expect.objectContaining({
      name: 'Notify Overdue',
      trigger: 6,
      documentType: 'SalesInvoice',
      action: 0,
      priority: 5,
    }));
    expect(routerMock.navigate).toHaveBeenCalledWith(['/automation']);
  });

  it('loads existing rule in edit mode and submits via update()', () => {
    const comp = createComponent('r-1');
    comp.ngOnInit();

    expect(comp.isEditMode()).toBe(true);
    expect(serviceMock.get).toHaveBeenCalledWith('r-1');
    expect(comp.form.get('name')?.value).toBe('Auto LHDN');
    expect(comp.form.get('trigger')?.disabled).toBe(true);

    comp.form.patchValue({ name: 'Auto LHDN Updated', priority: 20 });
    comp.save();

    expect(serviceMock.update).toHaveBeenCalledWith('r-1', expect.objectContaining({
      name: 'Auto LHDN Updated',
      action: 2,
      priority: 20,
    }));
    expect(routerMock.navigate).toHaveBeenCalledWith(['/automation']);
  });
});
