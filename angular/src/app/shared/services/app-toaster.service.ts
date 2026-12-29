import { Injectable } from '@angular/core';
import { Toaster, ToasterService } from '@abp/ng.theme.shared';

type ToastArgs = Parameters<ToasterService['show']>;

/** Errors carry the reason a request was refused, so they stay longer than ABP's 5 seconds. */
const ERROR_LIFE = 10_000;

/**
 * Keeps one copy of each error on screen. A failed request is reported by ApiErrorHandlerService
 * and again by the page that sent it, usually with the same text: the newer toast replaces the older.
 */
@Injectable({ providedIn: 'root' })
export class AppToasterService extends ToasterService {
  private readonly errorIds = new Map<string, Toaster.ToasterId>();

  override show(
    message: ToastArgs[0],
    title?: ToastArgs[1],
    severity: Toaster.Severity = 'neutral',
    options: Partial<Toaster.ToastOptions> = {},
  ): Toaster.ToasterId {
    if (severity !== 'error') return super.show(message, title, severity, options);

    const key = typeof message === 'string' ? message : JSON.stringify(message);
    const shown = this.errorIds.get(key);
    if (shown !== undefined) this.remove(shown as number);

    const id = super.show(message, title, severity, { life: ERROR_LIFE, ...options });
    this.errorIds.set(key, id);
    return id;
  }
}
