import { Injectable, inject } from '@angular/core';
import { HttpErrorResponse } from '@angular/common/http';
import { AbpFormatErrorHandlerService, ToasterService } from '@abp/ng.theme.shared';
import { extractAbpErrorMessage } from '../utils/abp-error.util';

/**
 * Replaces ABP's dialog for errors the API explains. The dialog only shows the general message,
 * not the detail or reason in the error data, and the page shows its own toast as well.
 * Runs before the page's error callback, so requests without one are still reported.
 */
@Injectable({ providedIn: 'root' })
export class ApiErrorHandlerService extends AbpFormatErrorHandlerService {
  private readonly toaster = inject(ToasterService);
  private response?: HttpErrorResponse;

  override canHandle(error: unknown): boolean {
    const handles = super.canHandle(error);
    if (handles) this.response = error as HttpErrorResponse;
    return handles;
  }

  override execute(): void {
    this.toaster.error(
      extractAbpErrorMessage(this.response, '::OperationFailed'),
      this.response?.error?.error?.code ?? '::Error',
    );
  }
}
