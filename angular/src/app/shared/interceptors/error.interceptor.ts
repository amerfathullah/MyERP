import { HttpInterceptorFn, HttpErrorResponse } from '@angular/common/http';
import { inject } from '@angular/core';
import { catchError, throwError } from 'rxjs';
import { ToasterService } from '@abp/ng.theme.shared';
import { extractAbpErrorOrNull } from '../utils/abp-error.util';

/**
 * Shows a toast for failed requests that carry no ABP error, such as a gateway or rate limit response.
 * Errors in ABP's format are reported by ApiErrorHandlerService, auth (401) and not-found (404) by ABP.
 */
export const errorInterceptor: HttpInterceptorFn = (req, next) => {
  const toaster = inject(ToasterService);

  return next(req).pipe(
    catchError((error: HttpErrorResponse) => {
      if (error.status === 401 || error.status === 404 || error.headers.has('_AbpErrorFormat')) {
        return throwError(() => error);
      }

      const abpError = error.error?.error;
      const abpMessage = extractAbpErrorOrNull(error);
      if (abpMessage) {
        toaster.error(abpMessage, abpError?.code ?? '::Error');
      } else if (error.status === 403) {
        toaster.warn('::AccessDenied', '::Error');
      } else if (error.status === 429) {
        toaster.warn('::RateLimited', '::Error');
      } else if (error.status >= 500) {
        toaster.error('::OperationFailed');
      }

      return throwError(() => error);
    })
  );
};
