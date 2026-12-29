import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext, type Type } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { BehaviorSubject, of, Subject, throwError } from 'rxjs';
import { LeadDetailComponent } from '../crm/leads/lead-detail.component';
import { PurchaseInvoiceDetailComponent } from '../purchasing/purchase-invoices/purchase-invoice-detail.component';
import { PurchaseOrderDetailComponent } from '../purchasing/purchase-orders/purchase-order-detail.component';
import { PurchaseReceiptDetailComponent } from '../purchasing/purchase-receipts/purchase-receipt-detail.component';
import { DeliveryNoteDetailComponent } from '../sales/delivery-notes/delivery-note-detail.component';
import { QuotationDetailComponent } from '../sales/quotations/quotation-detail.component';
import { SalesInvoiceDetailComponent } from '../sales/sales-invoices/sales-invoice-detail.component';
import { SalesOrderDetailComponent } from '../sales/sales-orders/sales-order-detail.component';
import { LeadService } from '../proxy/crm/lead.service';
import { PurchaseInvoiceService } from '../proxy/purchasing/purchase-invoice.service';
import { PurchaseOrderService } from '../proxy/purchasing/purchase-order.service';
import { PurchaseReceiptService } from '../proxy/purchasing/purchase-receipt.service';
import { DeliveryNoteService } from '../proxy/sales/delivery-note.service';
import { QuotationService } from '../proxy/sales/quotation.service';
import { SalesInvoiceService } from '../proxy/sales/sales-invoice.service';
import { SalesOrderService } from '../proxy/sales/sales-order.service';

interface Page {
  component: Type<any>;
  service: unknown;
  /** Component field that holds the document. */
  field: string;
  /** Service method behind each action -> what the user does to start it. */
  actions: Record<string, (comp: any) => void>;
}

const workflow = (name: string) => (comp: any) => comp.onWorkflowAction(name);
const submitAndCancel = { submit: workflow('submit'), cancel: workflow('cancel') };

const pages: Page[] = [
  {
    component: SalesInvoiceDetailComponent, service: SalesInvoiceService, field: 'invoice',
    actions: { ...submitAndCancel, post: workflow('post') },
  },
  {
    component: PurchaseInvoiceDetailComponent, service: PurchaseInvoiceService, field: 'invoice',
    actions: {
      ...submitAndCancel,
      post: workflow('post'),
      unblock: workflow('unblock'),
      block: (comp) => comp.submitBlock(),
    },
  },
  { component: PurchaseOrderDetailComponent, service: PurchaseOrderService, field: 'order', actions: submitAndCancel },
  { component: PurchaseReceiptDetailComponent, service: PurchaseReceiptService, field: 'receipt', actions: submitAndCancel },
  { component: DeliveryNoteDetailComponent, service: DeliveryNoteService, field: 'deliveryNote', actions: submitAndCancel },
  { component: QuotationDetailComponent, service: QuotationService, field: 'quotation', actions: submitAndCancel },
  { component: SalesOrderDetailComponent, service: SalesOrderService, field: 'order', actions: submitAndCancel },
  {
    component: LeadDetailComponent, service: LeadService, field: 'lead',
    actions: { qualify: (comp) => comp.qualify(), markLost: (comp) => comp.markLost() },
  },
];

const refused = () => throwError(() => ({ error: { error: { message: 'Refused by server' } } }));

function open(page: Page, route: unknown = { snapshot: { paramMap: { get: () => 'doc-1' } } }) {
  const service: Record<string, any> = {
    get: vi.fn().mockReturnValue(of({ id: 'doc-1', status: 'After' })),
    getPayments: vi.fn().mockReturnValue(of([])),
  };
  const toaster = { success: vi.fn(), error: vi.fn(), warn: vi.fn(), info: vi.fn() };
  const router = { navigate: vi.fn() };
  const provided = new Map<unknown, unknown>([
    [page.service, service],
    [ToasterService, toaster],
    [Router, router],
    [ActivatedRoute, route],
    [ConfirmationService, { warn: () => of(Confirmation.Status.confirm) }],
  ]);
  // The pages inject many services these actions never touch: anything not listed above is an empty object.
  const injector = { get: (token: unknown) => provided.get(token) ?? {} } as unknown as Injector;
  const comp: any = runInInjectionContext(injector, () => new page.component());
  comp[page.field] = { id: 'doc-1', status: 'Before' };
  return { comp, service, toaster, router };
}

describe('Detail page actions', () => {
  for (const page of pages) {
    describe(page.component.name, () => {
      for (const [method, start] of Object.entries(page.actions)) {
        it(`${method}: reloads only once the server is done`, () => {
          const { comp, service, toaster } = open(page);
          const pending = new Subject<unknown>();
          service[method] = vi.fn().mockReturnValue(pending);

          start(comp);
          expect(service[method].mock.calls[0][0]).toBe('doc-1');
          expect(service['get']).not.toHaveBeenCalled();
          expect(toaster.success).not.toHaveBeenCalled();

          pending.next({ id: 'doc-1' });
          expect(service['get']).toHaveBeenCalledTimes(1);
          expect(toaster.success).toHaveBeenCalledTimes(1);
          expect(comp[page.field].status).toBe('After');
        });

        it(`${method}: shows the refusal, keeps the page, and can be tried again`, () => {
          const { comp, service, toaster } = open(page);
          service[method] = vi.fn().mockReturnValueOnce(refused()).mockReturnValueOnce(of({ id: 'doc-1' }));

          start(comp);
          expect(toaster.error).toHaveBeenCalledWith('Refused by server');
          expect(service['get']).not.toHaveBeenCalled();
          expect(comp[page.field].status).toBe('Before');

          start(comp);
          expect(service[method]).toHaveBeenCalledTimes(2);
          expect(comp[page.field].status).toBe('After');
        });
      }
    });
  }

  it('leaves a lead only once it is deleted', () => {
    const { comp, service, toaster, router } = open(pages.find((p) => p.component === LeadDetailComponent)!);
    const pending = new Subject<void>();
    service['delete'] = vi.fn().mockReturnValueOnce(refused()).mockReturnValueOnce(pending);

    comp.delete();
    expect(toaster.error).toHaveBeenCalledWith('Refused by server');

    comp.delete();
    expect(router.navigate).not.toHaveBeenCalled();

    pending.next();
    expect(router.navigate).toHaveBeenCalledWith(['/crm/leads']);
  });
});

// Create Return, Create Debit Note and Amend open the new document on the same route, which keeps the component.
describe('Detail page when only the id in the URL changes', () => {
  const siblings = [
    SalesInvoiceDetailComponent, PurchaseInvoiceDetailComponent,
    DeliveryNoteDetailComponent, PurchaseReceiptDetailComponent,
  ].map((component) => pages.find((p) => p.component === component)!);

  function openOnRoute(page: Page) {
    const params = new BehaviorSubject(new Map([['id', 'original']]));
    const { comp, service } = open(page, { paramMap: params });
    const replies: Record<string, Subject<unknown>> = { original: new Subject(), copy: new Subject() };
    service['get'] = vi.fn((id: string) => replies[id]);
    // Lists the pages load next to the document
    for (const name of ['loadCompanyData', 'loadLinkedPayments']) if (comp[name]) comp[name] = vi.fn();
    service['getPaymentSchedule'] = service['getTimesheets'] = () => of([]);
    comp.warehouseService = { getList: () => of({ items: [] }) };
    comp.companyContext = { currentCompanyId: () => null };
    comp.ngOnInit();
    const reply = (id: string) => replies[id].next({ id, status: 'Draft', items: [] });
    return { comp, service, reply, show: (id: string) => params.next(new Map([['id', id]])) };
  }

  for (const page of siblings) {
    describe(page.component.name, () => {
      it('shows the new document', () => {
        const { comp, reply, show } = openOnRoute(page);
        reply('original');
        expect(comp[page.field].id).toBe('original');

        show('copy');
        reply('copy');
        expect(comp[page.field].id).toBe('copy');
      });

      it('does not keep the old document while the new one loads', () => {
        const { comp, reply, show } = openOnRoute(page);
        reply('original');
        show('copy');
        expect(comp[page.field]).toBeNull();
      });

      it('ignores a late reply for the old document', () => {
        const { comp, reply, show } = openOnRoute(page);
        show('copy');
        reply('copy');
        reply('original');
        expect(comp[page.field].id).toBe('copy');
      });

      it('stops listening when the page closes', () => {
        const { comp, service, show } = openOnRoute(page);
        comp.ngOnDestroy();
        show('copy');
        expect(service['get']).not.toHaveBeenCalledWith('copy');
      });
    });
  }
});
