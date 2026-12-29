import { describe, it, expect, vi } from 'vitest';
import { Injector, isSignal, runInInjectionContext, type Type } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { BehaviorSubject, of, Subject, throwError } from 'rxjs';
import { CashierClosingDetailComponent } from '../accounting/cashier-closing/cashier-closing-detail.component';
import { JournalEntryDetailComponent } from '../accounting/journal-entries/journal-entry-detail.component';
import { PaymentOrderDetailComponent } from '../accounting/payment-orders/payment-order-detail.component';
import { PaymentEntryDetailComponent } from '../accounting/payments/payment-entry-detail.component';
import { ProcessDeferredAccountingDetailComponent } from '../accounting/process-deferred-accounting/process-deferred-accounting-detail.component';
import { AssetDetailComponent } from '../assets/asset-detail/asset-detail.component';
import { LeadDetailComponent } from '../crm/leads/lead-detail.component';
import { ProjectDetailComponent } from '../projects/project-detail/project-detail.component';
import { PurchaseInvoiceDetailComponent } from '../purchasing/purchase-invoices/purchase-invoice-detail.component';
import { PurchaseOrderDetailComponent } from '../purchasing/purchase-orders/purchase-order-detail.component';
import { PurchaseReceiptDetailComponent } from '../purchasing/purchase-receipts/purchase-receipt-detail.component';
import { DeliveryNoteDetailComponent } from '../sales/delivery-notes/delivery-note-detail.component';
import { QuotationDetailComponent } from '../sales/quotations/quotation-detail.component';
import { SalesInvoiceDetailComponent } from '../sales/sales-invoices/sales-invoice-detail.component';
import { SalesOrderDetailComponent } from '../sales/sales-orders/sales-order-detail.component';
import { CashierClosingService } from '../proxy/accounting/cashier-closing.service';
import { JournalEntryService } from '../proxy/accounting/journal-entry.service';
import { PaymentEntryService } from '../proxy/accounting/payment-entry.service';
import { PaymentOrderService } from '../proxy/accounting/payment-order.service';
import { ProcessDeferredAccountingService } from '../proxy/accounting/process-deferred-accounting.service';
import { AssetService } from '../proxy/assets/asset.service';
import { LeadService } from '../proxy/crm/lead.service';
import { ProjectService } from '../proxy/projects/project.service';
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

/** Pages whose own actions are tested elsewhere, listed here for the route change only. */
const routePages: Page[] = [
  { component: JournalEntryDetailComponent, service: JournalEntryService, field: 'je', actions: {} },
  { component: PaymentEntryDetailComponent, service: PaymentEntryService, field: 'entry', actions: {} },
  { component: PaymentOrderDetailComponent, service: PaymentOrderService, field: 'd', actions: {} },
  { component: CashierClosingDetailComponent, service: CashierClosingService, field: 'closing', actions: {} },
  { component: ProcessDeferredAccountingDetailComponent, service: ProcessDeferredAccountingService, field: 'process', actions: {} },
  { component: AssetDetailComponent, service: AssetService, field: 'asset', actions: {} },
  { component: ProjectDetailComponent, service: ProjectService, field: 'project', actions: {} },
];

const shown = (comp: any, page: Page) => isSignal(comp[page.field]) ? comp[page.field]() : comp[page.field];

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
    [FormBuilder, new FormBuilder()],
    [Router, router],
    [ActivatedRoute, route],
    [ConfirmationService, { warn: () => of(Confirmation.Status.confirm) }],
  ]);
  // The pages inject many services these actions never touch: anything not listed above is an empty object.
  const injector = { get: (token: unknown) => provided.get(token) ?? {} } as unknown as Injector;
  const comp: any = runInInjectionContext(injector, () => new page.component());
  const before = { id: 'doc-1', status: 'Before' };
  if (isSignal(comp[page.field])) comp[page.field].set(before);
  else comp[page.field] = before;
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

// Create Return, Amend, Reverse, Split, Duplicate and the first save open the new document on the same route,
// which keeps the component.
describe('Detail page when only the id in the URL changes', () => {
  const siblings = [
    ...[
      SalesInvoiceDetailComponent, PurchaseInvoiceDetailComponent,
      DeliveryNoteDetailComponent, PurchaseReceiptDetailComponent,
    ].map((component) => pages.find((p) => p.component === component)!),
    ...routePages,
  ];
  const pageOf = (component: Type<any>) => siblings.find((p) => p.component === component)!;

  function openOnRoute(page: Page, first = 'original') {
    const params = new BehaviorSubject(new Map([['id', first]]));
    const route = { paramMap: params, get snapshot() { return { paramMap: params.value }; } };
    const { comp, service, router } = open(page, route);
    const replies: Record<string, Subject<unknown>> = { original: new Subject(), copy: new Subject() };
    service['get'] = vi.fn((id: string) => replies[id]);
    // Lists the pages load next to the document
    for (const name of ['loadCompanyData', 'loadLinkedPayments']) if (comp[name]) comp[name] = vi.fn();
    service['getPaymentSchedule'] = service['getTimesheets'] = service['getTasks'] = () => of([]);
    comp.warehouseService = comp.accountService = { getList: () => of({ items: [] }) };
    comp.companyService = { getList: () => of({ items: [{ id: 'company' }] }) };
    comp.paymentReconciliationService = { getLinkedAllocations: () => of([{ invoiceVoucherId: 'invoice' }]) };
    comp.assetActivityService = { getListByAsset: (id: string) => of([{ id }]) };
    comp.assetMaintenanceService = { getByAsset: () => of(null) };
    comp.assetMaintenanceLogService = { getLogsByAsset: () => of([]) };
    comp.companyContext = { currentCompanyId: () => null };
    comp.ngOnInit();
    const document = (id: string) => ({
      id, status: 'Draft', items: [], outstandingAmount: 0, netAmount: 0,
      date: '2026-01-01', postingDate: '2026-01-01', startDate: '2026-01-01', endDate: '2026-01-31',
    });
    const reply = (id: string, extra = {}) => replies[id].next({ ...document(id), ...extra });
    return { comp, service, router, reply, document, show: (id: string) => params.next(new Map([['id', id]])) };
  }

  for (const page of siblings) {
    describe(page.component.name, () => {
      it('shows the new document', () => {
        const { comp, reply, show } = openOnRoute(page);
        reply('original');
        expect(shown(comp, page).id).toBe('original');

        show('copy');
        reply('copy');
        expect(shown(comp, page).id).toBe('copy');
      });

      it('does not keep the old document while the new one loads', () => {
        const { comp, reply, show } = openOnRoute(page);
        reply('original');
        show('copy');
        expect(shown(comp, page)).toBeNull();
      });

      it('ignores a late reply for the old document', () => {
        const { comp, reply, show } = openOnRoute(page);
        show('copy');
        reply('copy');
        reply('original');
        expect(shown(comp, page).id).toBe('copy');
      });

      it('stops listening when the page closes', () => {
        const { comp, service, show } = openOnRoute(page);
        comp.ngOnDestroy();
        show('copy');
        expect(service['get']).not.toHaveBeenCalledWith('copy');
      });
    });
  }

  it('journal entry: clears the totals', () => {
    const { comp, reply, show } = openOnRoute(pageOf(JournalEntryDetailComponent));
    reply('original', { lines: [{ isDebit: true, amount: 100 }] });
    expect(comp.totalDebit()).toBe(100);

    show('copy');
    expect([comp.totalDebit(), comp.totalCredit(), comp.difference()]).toEqual([0, 0, 0]);
  });

  it('payment entry: closes the unreconcile dialog and drops its allocations', () => {
    const { comp, reply, show } = openOnRoute(pageOf(PaymentEntryDetailComponent));
    reply('original', { status: 'Posted', references: [{}], taxes: [{}] });
    comp.openUnreconcileModal();
    expect(comp.linkedAllocations()).toHaveLength(1);

    show('copy');
    expect(comp.showUnreconcileModal()).toBe(false);
    expect([comp.linkedAllocations(), comp.references(), comp.taxes()]).toEqual([[], [], []]);
  });

  for (const [name, component, action] of [
    ['payment order: cancel', PaymentOrderDetailComponent, 'cancel'],
    ['payment entry: delete', PaymentEntryDetailComponent, 'deleteEntry'],
  ] as const) {
    it(`${name} confirmed after the URL changed still acts on the document it was asked for`, () => {
      const { comp, service, reply, show } = openOnRoute(pageOf(component));
      const answer = new Subject<Confirmation.Status>();
      comp.confirmation = { warn: () => answer };
      service['cancel'] = service['delete'] = vi.fn().mockReturnValue(of({}));
      reply('original');

      comp[action]();
      show('copy');
      reply('copy');
      answer.next(Confirmation.Status.confirm);
      expect(service['cancel']).toHaveBeenCalledWith('original');
    });
  }

  for (const component of [CashierClosingDetailComponent, ProcessDeferredAccountingDetailComponent]) {
    it(`${component.name}: saving a new one turns the page into an edit of it`, () => {
      const page = pageOf(component);
      const { comp, service, reply, show } = openOnRoute(page, 'new');
      service['create'] = vi.fn().mockReturnValue(of({ id: 'copy' }));
      service['update'] = vi.fn().mockReturnValue(of({ id: 'copy' }));
      expect(comp.isNew).toBe(true);

      comp.save();
      show('copy');
      expect(comp.isNew).toBe(false);
      reply('copy');
      comp.save();
      expect(service['create']).toHaveBeenCalledTimes(1);
      expect(service['update']).toHaveBeenCalledWith('copy', expect.anything());
    });

    it(`${component.name}: a late submit reply does not replace the new document`, () => {
      const page = pageOf(component);
      const { comp, service, reply, show } = openOnRoute(page);
      const submitted = new Subject<unknown>();
      service['submit'] = () => submitted;
      comp.localization = { instant: (key: string) => key };
      reply('original');
      comp.submit();
      show('copy');
      reply('copy');
      submitted.next({ id: 'original', isSubmitted: true });
      expect(shown(comp, page).id).toBe('copy');
      expect(comp.form.enabled).toBe(true);
    });
  }

  it('cashier closing: does not carry the payments over', () => {
    const { comp, reply, show } = openOnRoute(pageOf(CashierClosingDetailComponent));
    reply('original', { custody: 50, payments: [{ modeOfPayment: 'Cash', amount: 10 }] });
    expect(comp.payments.length).toBe(1);
    show('copy');
    expect(comp.payments.length).toBe(0);
    expect(comp.form.value.custody).toBe(0);
  });

  it('process deferred accounting: a submitted document does not leave the form disabled', () => {
    const { comp, reply, show } = openOnRoute(pageOf(ProcessDeferredAccountingDetailComponent));
    reply('original', { isSubmitted: true });
    expect(comp.form.disabled).toBe(true);
    comp.previewResult = { items: [] };

    show('copy');
    reply('copy');
    expect(comp.form.enabled).toBe(true);
    expect(comp.previewResult).toBeNull();
  });

  it('asset: split opens the new asset without reloading the original', () => {
    const { comp, service, router, reply, show } = openOnRoute(pageOf(AssetDetailComponent));
    service['split'] = vi.fn().mockReturnValue(of({ id: 'copy' }));
    reply('original', { status: 1, assetQuantity: 3 });
    comp.onAction('split');
    comp.showActivityForm = true;
    comp.confirmSplit();
    expect(router.navigate).toHaveBeenCalledWith(['/assets', 'copy']);
    expect(service['get'].mock.calls).toEqual([['original']]);

    show('copy');
    expect([comp.showSplitForm, comp.showActivityForm]).toEqual([false, false]);
    expect(comp.assetActivities()).toEqual([{ id: 'copy' }]);
  });

  it('asset: an action that finishes after the URL changed reloads the asset on screen', () => {
    const { comp, service, reply, show } = openOnRoute(pageOf(AssetDetailComponent));
    const done = new Subject<unknown>();
    service['scrap'] = () => done;
    reply('original', { status: 1 });
    comp.confirmScrap();
    show('copy');
    done.next({});
    expect(service['get']).toHaveBeenLastCalledWith('copy');
    expect(comp.assetActivities()).toEqual([{ id: 'copy' }]);
  });

  it('project: duplicate closes its form and the ones open for the old project', () => {
    const { comp, service, router, reply, show } = openOnRoute(pageOf(ProjectDetailComponent));
    service['duplicateProject'] = vi.fn().mockReturnValue(of({ id: 'copy' }));
    const started = new Subject<unknown>();
    service['startTask'] = () => started;
    reply('original');
    comp.startTask({ id: 'task' });
    comp.openEditTask({ id: 'task' });
    comp.showTaskForm = true;
    comp.showDuplicateForm.set(true);
    comp.duplicateName = 'Copy';
    comp.duplicateProject();
    expect(router.navigate).toHaveBeenCalledWith(['/projects', 'copy']);

    show('copy');
    expect(comp.loading()).toBe(true);
    expect([comp.showDuplicateForm(), comp.duplicateName, comp.showTaskForm, comp.editingTask()]).toEqual([false, '', false, null]);
    // The task of the old project finishes while the new project is still loading
    service['getTasks'] = vi.fn().mockReturnValue(of([]));
    started.next({});
    expect(service['getTasks']).toHaveBeenCalledWith('copy');
  });
});
