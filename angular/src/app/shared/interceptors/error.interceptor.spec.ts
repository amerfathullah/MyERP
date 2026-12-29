import { describe, it, expect, vi } from 'vitest';
import { ApplicationRef, Injector, runInInjectionContext } from '@angular/core';
import { HttpErrorResponse, HttpHeaders, HttpRequest } from '@angular/common/http';
import { AuthService, ContentProjectionService } from '@abp/ng.core';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { errorInterceptor } from './error.interceptor';
import { ApiErrorHandlerService } from '../services/api-error-handler.service';
import { AppToasterService } from '../services/app-toaster.service';
import { extractAbpErrorMessage } from '../utils/abp-error.util';

function setup() {
  let toasts: any[] = [];
  const container = {
    instance: { setToasts: (value: any[]) => (toasts = value) },
    changeDetectorRef: { detectChanges: vi.fn() },
  };
  const confirmation = { error: vi.fn() };
  const injector = Injector.create({
    providers: [
      { provide: ApplicationRef, useValue: { tick: vi.fn() } },
      { provide: ContentProjectionService, useValue: { projectContent: () => container } },
      { provide: ConfirmationService, useValue: confirmation },
      { provide: AuthService, useValue: {} },
    ],
  });
  const toaster = runInInjectionContext(injector, () => new AppToasterService());
  const child = Injector.create({ providers: [{ provide: ToasterService, useValue: toaster }], parent: injector });
  const handler = runInInjectionContext(child, () => new ApiErrorHandlerService());

  /** Follows a failed request in order: interceptor, ABP error handler, then the page's callback. */
  const fail = (error: HttpErrorResponse, pageFallback?: string) =>
    runInInjectionContext(child, () => errorInterceptor(new HttpRequest('GET', '/api'), () => throwError(() => error)))
      .subscribe({
        error: (err) => {
          if (handler.canHandle(err)) handler.execute();
          if (pageFallback) toaster.error(extractAbpErrorMessage(err, pageFallback));
        },
      });

  return { fail, toaster, confirmation, toasts: () => toasts };
}

const refused = (error: any, status = 403) =>
  new HttpErrorResponse({ status, error: { error }, headers: new HttpHeaders({ _AbpErrorFormat: 'true' }) });

describe('Failed request messages', () => {
  it('shows one toast and no dialog when the page reports the error too', () => {
    const { fail, toasts, confirmation } = setup();
    fail(refused({ code: 'MyERP:01001', message: 'Generic', data: { detail: 'Fiscal year FY 2025 is closed' } }), '::PostFailed');
    expect(toasts().map((t) => t.message)).toEqual(['Fiscal year FY 2025 is closed']);
    expect(confirmation.error).not.toHaveBeenCalled();
  });

  it('shows one toast when the page stays silent', () => {
    const { fail, toasts } = setup();
    fail(refused({ code: 'MyERP:05002', message: 'Insufficient stock for Item A' }));
    expect(toasts()).toMatchObject([{ message: 'Insufficient stock for Item A', title: 'MyERP:05002', severity: 'error' }]);
  });

  it('shows one toast again when the same request is refused again', () => {
    const { fail, toasts } = setup();
    const error = refused({ message: 'Insufficient stock for Item A' });
    fail(error, '::PostFailed');
    const first = toasts()[0].options.id;
    fail(error, '::PostFailed');
    expect(toasts()).toHaveLength(1);
    expect(toasts()[0].options.id).not.toBe(first);
  });

  it('shows the reason for each rejected field', () => {
    const { fail, toasts } = setup();
    fail(refused({
      message: 'Your request is not valid!',
      validationErrors: [{ message: 'Name is required.' }, { message: 'Quantity must be positive.' }],
    }, 400), '::SaveFailed');
    expect(toasts().map((t) => t.message)).toEqual(['Name is required. Quantity must be positive.']);
  });

  it('keeps different errors and repeated successes', () => {
    const { toaster, toasts } = setup();
    toaster.error('First');
    toaster.error('Second');
    toaster.success('::SuccessfullySaved');
    toaster.success('::SuccessfullySaved');
    expect(toasts().map((t) => t.message)).toEqual(['First', 'Second', '::SuccessfullySaved', '::SuccessfullySaved']);
  });

  it.each([
    [401, []],
    [404, []],
    [422, []],
    [403, [['::AccessDenied', 'warning']]],
    [429, [['::RateLimited', 'warning']]],
    [502, [['::OperationFailed', 'error']]],
  ])('reports status %i without an ABP error', (status, expected) => {
    const { fail, toasts } = setup();
    fail(new HttpErrorResponse({ status }));
    expect(toasts().map((t) => [t.message, t.severity])).toEqual(expected);
  });
});
