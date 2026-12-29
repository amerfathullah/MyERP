import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute } from '@angular/router';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { IssueDetailComponent } from './issue-detail.component';
import { IssueDetailService } from '../../shared/services/detail-services';

describe('IssueDetailComponent', () => {
  it('surfaces error toast when loading issue detail fails', () => {
    const serviceMock = {
      get: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Issue not found' } } }))),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'iss-1' } } } },
        { provide: IssueDetailService, useValue: serviceMock },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new IssueDetailComponent());
    comp.ngOnInit();

    expect(toasterMock.error).toHaveBeenCalledWith('Issue not found');
  });

  it('prefers nested ABP data.detail and data.reason over generic message', () => {
    const serviceMock = {
      get: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { data: { detail: 'Issue belongs to another tenant' }, message: 'Failed' } } }))
      ),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'iss-1' } } } },
        { provide: IssueDetailService, useValue: serviceMock },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new IssueDetailComponent());
    comp.ngOnInit();

    expect(toasterMock.error).toHaveBeenCalledWith('Issue belongs to another tenant');
  });

  it('passes resolution notes on resolve and confirms cancel action', () => {
    const serviceMock = {
      get: vi.fn().mockReturnValue(of({ id: 'iss-1', subject: 'Outage', status: 0, totalHoldTimeSeconds: 5400 })),
      resolve: vi.fn().mockReturnValue(of({ id: 'iss-1', status: 3 })),
      cancel: vi.fn().mockReturnValue(of({ id: 'iss-1', status: 4 })),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'iss-1' } } } },
        { provide: IssueDetailService, useValue: serviceMock },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new IssueDetailComponent());
    comp.ngOnInit();
    expect(comp.formatHoldHours(5400)).toBe('1.50h');

    comp.resolutionText = 'Restarted service';
    comp.action('resolve');
    expect(serviceMock.resolve).toHaveBeenCalledWith('iss-1', { resolution: 'Restarted service' });

    comp.confirmCancel();
    expect(serviceMock.cancel).toHaveBeenCalledWith('iss-1');
  });

  it('reloads issue when route paramMap id changes so actions target the displayed issue', async () => {
    const { BehaviorSubject } = await import('rxjs');
    const paramMap$ = new BehaviorSubject<{ get: (k: string) => string | null }>({ get: (k: string) => (k === 'id' ? 'iss-child' : null) });
    const serviceMock = {
      get: vi.fn((id: string) => of({ id, subject: `Issue ${id}`, status: 0 })),
      hold: vi.fn().mockReturnValue(of({})),
    };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { paramMap: paramMap$.asObservable() } },
        { provide: IssueDetailService, useValue: serviceMock },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new IssueDetailComponent());
    comp.ngOnInit();
    expect(comp.d?.id).toBe('iss-child');

    paramMap$.next({ get: (k: string) => (k === 'id' ? 'iss-parent' : null) });
    expect(comp.d?.id).toBe('iss-parent');
    expect(serviceMock.get).toHaveBeenCalledWith('iss-parent');

    comp.action('hold');
    expect(serviceMock.hold).toHaveBeenCalledWith('iss-parent');
    comp.ngOnDestroy();
  });
});
