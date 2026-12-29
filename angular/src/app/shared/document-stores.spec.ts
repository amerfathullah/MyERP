import { describe, it, expect, vi } from 'vitest';
import { Injector } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { LeadStore } from '../crm/store/lead.store';
import { PurchaseInvoiceStore } from '../purchasing/store/purchase-invoice.store';
import { PurchaseOrderStore } from '../purchasing/store/purchase-order.store';
import { PurchaseReceiptStore } from '../purchasing/store/purchase-receipt.store';
import { DeliveryNoteStore } from '../sales/store/delivery-note.store';
import { QuotationStore } from '../sales/store/quotation.store';
import { SalesInvoiceStore } from '../sales/store/sales-invoice.store';
import { SalesOrderStore } from '../sales/store/sales-order.store';
import { LeadService } from '../proxy/crm/lead.service';
import { PurchaseInvoiceService } from '../proxy/purchasing/purchase-invoice.service';
import { PurchaseOrderService } from '../proxy/purchasing/purchase-order.service';
import { PurchaseReceiptService } from '../proxy/purchasing/purchase-receipt.service';
import { DeliveryNoteService } from '../proxy/sales/delivery-note.service';
import { QuotationService } from '../proxy/sales/quotation.service';
import { SalesInvoiceService } from '../proxy/sales/sales-invoice.service';
import { SalesOrderService } from '../proxy/sales/sales-order.service';

/** Store, its service, and [store method, service method] for everything the pages call on it. */
const stores: [name: string, store: any, service: any, methods: [string, string][]][] = [
  ['SalesInvoiceStore', SalesInvoiceStore, SalesInvoiceService, [
    ['loadInvoices', 'getList'], ['submitInvoice', 'submit'], ['postInvoice', 'post'],
    ['cancelInvoice', 'cancel'], ['deleteInvoice', 'cancel'], ['create', 'create'], ['update', 'create'],
  ]],
  ['PurchaseInvoiceStore', PurchaseInvoiceStore, PurchaseInvoiceService, [
    ['load', 'getList'], ['submitInvoice', 'submit'], ['postInvoice', 'post'], ['cancelInvoice', 'cancel'],
    ['create', 'create'],
  ]],
  ['LeadStore', LeadStore, LeadService, [
    ['load', 'getList'], ['qualify', 'qualify'], ['markLost', 'markLost'], ['remove', 'delete'],
    ['create', 'create'], ['update', 'update'],
  ]],
  ['PurchaseOrderStore', PurchaseOrderStore, PurchaseOrderService, [
    ['load', 'getList'], ['create', 'create'], ['remove', 'cancel'],
  ]],
  ['PurchaseReceiptStore', PurchaseReceiptStore, PurchaseReceiptService, [['load', 'getList'], ['create', 'create'], ['submitReceipt', 'submit']]],
  ['DeliveryNoteStore', DeliveryNoteStore, DeliveryNoteService, [['load', 'getList'], ['create', 'create'], ['submitNote', 'submit']]],
  ['QuotationStore', QuotationStore, QuotationService, [['load', 'getList'], ['create', 'create'], ['submitQuotation', 'submit']]],
  ['SalesOrderStore', SalesOrderStore, SalesOrderService, [['load', 'getList'], ['create', 'create'], ['submitOrder', 'submit']]],
];

describe('Document stores', () => {
  for (const [name, store, service, methods] of stores) {
    for (const [method, call] of methods) {
      it(`${name}.${method} works again after a failure`, () => {
        const request = vi.fn()
          .mockReturnValueOnce(throwError(() => ({ error: { error: { message: 'Refused by server' } } })))
          .mockReturnValue(of({ id: 'doc-1', items: [], totalCount: 0 }));
        const toaster = { success: vi.fn(), error: vi.fn() };
        const instance = Injector.create({
          providers: [
            store,
            { provide: service, useValue: { [call]: request } },
            { provide: ToasterService, useValue: toaster },
          ],
        }).get<any>(store);

        instance[method]('doc-1');
        expect(toaster.error).toHaveBeenCalledTimes(1);
        expect(instance.isLoading()).toBe(false);

        instance[method]('doc-1');
        expect(request).toHaveBeenCalledTimes(2);
        expect(toaster.error).toHaveBeenCalledTimes(1);
        expect(instance.isLoading()).toBe(false);
      });
    }
  }
});
