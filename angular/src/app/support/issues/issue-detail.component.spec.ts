import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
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
});
