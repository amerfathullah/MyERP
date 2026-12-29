import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';

// Finds every signal store, so a new one is checked without being listed here.
// The sales, purchase document and lead stores are checked in document-stores.spec.ts.
const storeFiles = (import.meta as any).glob(
  ['../**/store/*.store.ts', '!../sales/**', '!../purchasing/store/purchase-*', '!../crm/store/lead.store.ts'],
  { eager: true },
) as Record<string, Record<string, any>>;

/** Fits every method: they take an id, a form or an object holding both. */
const input = { id: 'doc-1', requestId: 'doc-1', goalId: 'doc-1', input: {} };

function setup(store: any) {
  const request = vi.fn();
  const service = new Proxy({}, { get: () => request });
  const toaster = { success: vi.fn(), error: vi.fn(), info: vi.fn(), warn: vi.fn() };
  const root = Injector.create({ providers: [] });
  const injector = {
    get: (token: any, fallback?: any, options?: any) => {
      if (token === ToasterService) return toaster;
      if (/(?<!Context)Service$/.test(token?.name ?? '')) return service;
      return root.get(token, fallback, options);
    },
  } as unknown as Injector;
  return { instance: runInInjectionContext(injector, () => new store()) as any, request, toaster };
}

/** Reads as a saved document, a page of results or a plain list, whichever the method expects. */
const response = Object.assign([], { id: 'doc-1', items: [], totalCount: 0 });

/** Methods made with rxMethod are functions with a destroy function on them. */
const requestMethods = (instance: any) =>
  Object.keys(instance).filter((key) => typeof instance[key] === 'function' && typeof instance[key].destroy === 'function');

describe('Signal stores after a failed request', () => {
  const stores = Object.values(storeFiles).flatMap((file) =>
    Object.entries(file).filter(([name]) => name.endsWith('Store')));

  it('finds the stores', () => {
    expect(stores.length).toBeGreaterThanOrEqual(31);
  });

  for (const [name, store] of stores) {
    const methods = requestMethods(setup(store).instance);

    it(`${name} has request methods`, () => expect(methods.length).toBeGreaterThan(0));

    for (const method of methods) {
      it(`${name}.${method} can be tried again`, () => {
        const { instance, request, toaster } = setup(store);
        request
          .mockReturnValueOnce(throwError(() => ({ error: { error: { message: 'Refused by server' } } })))
          .mockReturnValue(of(response));

        instance[method](input);
        expect(request).toHaveBeenCalledTimes(1);
        expect(toaster.error).toHaveBeenCalledTimes(1);
        expect(instance.isLoading?.() ?? false).toBe(false);

        instance[method](input);
        expect(request).toHaveBeenCalledTimes(2);
        expect(toaster.error).toHaveBeenCalledTimes(1);
        expect(instance.isLoading?.() ?? false).toBe(false);
      });
    }
  }
});
