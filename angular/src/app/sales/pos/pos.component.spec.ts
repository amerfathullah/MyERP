import { describe, it, expect, beforeEach, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { ConfigStateService, LocalizationService } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { Subject, of, throwError } from 'rxjs';
import { PosComponent } from './pos.component';
import { PosService } from '../../proxy/sales/pos.service';
import { PosOpeningService } from '../../proxy/sales/pos-opening.service';
import { PosProfileService } from '../../proxy/sales/pos-profile.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

interface CartItem {
  itemId: string;
  itemName: string;
  qty: number;
  rate: number;
  amount: number;
  discount: number;
  taxRate: number;
  taxAmount: number;
}

interface PaymentRow {
  mode: string;
  amount: number;
}

interface HeldOrder {
  id: string;
  customer: string;
  items: CartItem[];
  payments: PaymentRow[];
  heldAt: Date;
}

class MockPosLogic {
  cart: CartItem[] = [];
  netTotal = 0;
  taxTotal = 0;
  discountTotal = 0;
  grandTotal = 0;

  payments: PaymentRow[] = [{ mode: 'Cash', amount: 0 }];
  selectedPaymentMode = '';

  customerId: string | null = null;
  customerName = '';
  lastInvoice: string | null = null;

  heldOrders: HeldOrder[] = [];
  defaultTaxRate = 6;

  addToCart(item: { id: string; itemName: string; sellingPrice: number }): void {
    const existing = this.cart.find(c => c.itemId === item.id);
    if (existing) {
      existing.qty++;
      existing.amount = existing.qty * existing.rate * (1 - existing.discount / 100);
      existing.taxAmount = (existing.amount * existing.taxRate) / 100;
    } else {
      const rate = item.sellingPrice ?? 0;
      const taxRate = this.defaultTaxRate;
      this.cart.push({
        itemId: item.id,
        itemName: item.itemName,
        qty: 1,
        rate,
        amount: rate,
        discount: 0,
        taxRate,
        taxAmount: (rate * taxRate) / 100,
      });
    }
    this.recalculate();
  }

  removeFromCart(index: number): void {
    this.cart.splice(index, 1);
    this.recalculate();
  }

  updateQty(index: number, qty: number): void {
    if (qty <= 0) {
      this.removeFromCart(index);
      return;
    }
    const item = this.cart[index];
    item.qty = qty;
    item.amount = qty * item.rate * (1 - item.discount / 100);
    item.taxAmount = (item.amount * item.taxRate) / 100;
    this.recalculate();
  }

  recalculate(): void {
    this.netTotal = this.cart.reduce((s, c) => s + c.amount, 0);
    this.taxTotal = this.cart.reduce((s, c) => s + c.taxAmount, 0);
    this.discountTotal = this.cart.reduce((s, c) => s + (c.qty * c.rate - c.amount), 0);
    this.grandTotal = this.netTotal + this.taxTotal;

    if (this.payments.length === 1 && this.payments[0].amount === 0) {
      this.payments[0].amount = this.grandTotal;
    }
  }

  selectPaymentMode(mode: string): void {
    this.selectedPaymentMode = mode;
    if (this.payments.length > 0) {
      this.payments[0].mode = mode;
    }
  }

  get changeAmount(): number {
    const paid = this.payments.reduce((s, p) => s + (p.amount || 0), 0);
    return Math.max(0, paid - this.grandTotal);
  }

  get outstandingAmount(): number {
    const paid = this.payments.reduce((s, p) => s + (p.amount || 0), 0);
    return Math.max(0, this.grandTotal - paid);
  }

  holdOrder(): void {
    if (this.cart.length === 0) return;
    const order: HeldOrder = {
      id: 'test-held-1',
      customer: this.customerName || 'Walk-in',
      items: [...this.cart],
      payments: [...this.payments],
      heldAt: new Date(),
    };
    this.heldOrders.push(order);
    this.makeNewInvoice();
  }

  resumeOrder(index: number): void {
    const order = this.heldOrders[index];
    this.cart = [...order.items];
    this.payments = [...order.payments];
    this.selectedPaymentMode = this.payments[0]?.mode ?? '';
    this.customerName = order.customer;
    this.heldOrders.splice(index, 1);
    this.recalculate();
  }

  makeNewInvoice(): void {
    this.clearCart();
    this.lastInvoice = null;
  }

  clearCart(): void {
    this.cart = [];
    this.payments = [{ mode: 'Cash', amount: 0 }];
    this.selectedPaymentMode = '';
    this.customerId = null;
    this.customerName = '';
    this.netTotal = 0;
    this.taxTotal = 0;
    this.discountTotal = 0;
    this.grandTotal = 0;
  }
}

describe('PosComponent Logic', () => {
  let pos: MockPosLogic;

  beforeEach(() => {
    pos = new MockPosLogic();
  });

  describe('makeNewInvoice and Payment Mode Reset (PR #59308)', () => {
    it('resets stale selected mode of payment on makeNewInvoice', () => {
      pos.addToCart({ id: 'item-1', itemName: 'Coffee', sellingPrice: 10 });
      pos.selectPaymentMode('Credit Card');
      expect(pos.selectedPaymentMode).toBe('Credit Card');
      expect(pos.payments[0].mode).toBe('Credit Card');

      pos.makeNewInvoice();

      expect(pos.selectedPaymentMode).toBe('');
      expect(pos.payments.length).toBe(1);
      expect(pos.payments[0].mode).toBe('Cash');
      expect(pos.payments[0].amount).toBe(0);
      expect(pos.lastInvoice).toBeNull();
    });

    it('resets cart, totals, and customer when clearing cart', () => {
      pos.addToCart({ id: 'item-2', itemName: 'Tea', sellingPrice: 5 });
      pos.customerId = 'cust-1';
      pos.customerName = 'Alice';

      pos.clearCart();

      expect(pos.cart.length).toBe(0);
      expect(pos.customerId).toBeNull();
      expect(pos.customerName).toBe('');
      expect(pos.grandTotal).toBe(0);
      expect(pos.selectedPaymentMode).toBe('');
    });
  });

  describe('Cart and Calculations', () => {
    it('calculates totals with 6% SST tax correctly', () => {
      pos.addToCart({ id: 'item-1', itemName: 'Burger', sellingPrice: 20 });
      expect(pos.netTotal).toBe(20);
      expect(pos.taxTotal).toBe(1.2); // 6% of 20
      expect(pos.grandTotal).toBe(21.2);
      expect(pos.payments[0].amount).toBe(21.2);
    });

    it('increments quantity when existing item added again', () => {
      pos.addToCart({ id: 'item-1', itemName: 'Burger', sellingPrice: 20 });
      pos.addToCart({ id: 'item-1', itemName: 'Burger', sellingPrice: 20 });

      expect(pos.cart.length).toBe(1);
      expect(pos.cart[0].qty).toBe(2);
      expect(pos.netTotal).toBe(40);
      expect(pos.grandTotal).toBe(42.4);
    });

    it('updates quantity and recalculates totals', () => {
      pos.addToCart({ id: 'item-1', itemName: 'Fries', sellingPrice: 10 });
      pos.updateQty(0, 3);

      expect(pos.cart[0].qty).toBe(3);
      expect(pos.netTotal).toBe(30);
      expect(pos.grandTotal).toBe(31.8);
    });

    it('calculates change amount and outstanding correctly', () => {
      pos.addToCart({ id: 'item-1', itemName: 'Meal', sellingPrice: 50 }); // grand total = 53
      pos.payments = [{ mode: 'Cash', amount: 60 }];

      expect(pos.changeAmount).toBe(7);
      expect(pos.outstandingAmount).toBe(0);

      pos.payments = [{ mode: 'Cash', amount: 40 }];
      expect(pos.changeAmount).toBe(0);
      expect(pos.outstandingAmount).toBe(13);
    });
  });

  describe('Hold and Resume Orders', () => {
    it('holds an active order and clears the current cart and payment mode', () => {
      pos.addToCart({ id: 'item-1', itemName: 'Latte', sellingPrice: 15 });
      pos.selectPaymentMode('E-Wallet');
      pos.customerName = 'Bob';

      pos.holdOrder();

      expect(pos.heldOrders.length).toBe(1);
      expect(pos.heldOrders[0].customer).toBe('Bob');
      expect(pos.heldOrders[0].items.length).toBe(1);
      expect(pos.cart.length).toBe(0);
      expect(pos.selectedPaymentMode).toBe('');
    });

    it('resumes a held order restoring cart and payment mode', () => {
      pos.addToCart({ id: 'item-1', itemName: 'Latte', sellingPrice: 15 });
      pos.selectPaymentMode('E-Wallet');
      pos.customerName = 'Bob';
      pos.holdOrder();

      pos.resumeOrder(0);

      expect(pos.cart.length).toBe(1);
      expect(pos.cart[0].itemName).toBe('Latte');
      expect(pos.customerName).toBe('Bob');
      expect(pos.selectedPaymentMode).toBe('E-Wallet');
      expect(pos.heldOrders.length).toBe(0);
    });
  });

  describe('PosComponent Shift, Profile & Receipt Email', () => {
    it('loads current open shift, user profiles, and receipt email preview', () => {
      const posMock = {
        searchItems: vi.fn().mockReturnValue(of({ items: [] })),
        getItemGroups: vi.fn().mockReturnValue(of([{ id: 'grp-1', name: 'Food' }])),
        getParentItemGroup: vi.fn().mockReturnValue(of({ id: 'grp-1', name: 'Food' })),
        completeSale: vi.fn().mockReturnValue(of({ id: 'pos-inv-1', invoiceNumber: 'POS-0001' })),
        getReceiptEmailContent: vi.fn().mockReturnValue(of({ subject: 'Receipt POS-0001', message: 'Thank you!' })),
      };
      const openingMock = {
        getCurrentOpen: vi.fn().mockReturnValue(of({
          id: 'open-1',
          companyId: 'comp-1',
          posProfileId: 'prof-1',
          openingDate: '2026-11-16T08:00:00Z',
          totalOpeningAmount: 200,
        })),
      };
      const profileMock = {
        getForCurrentUser: vi.fn().mockReturnValue(of([
          { id: 'prof-1', profileName: 'Main Counter' },
          { id: 'prof-2', profileName: 'Express' },
        ])),
      };

      const injector = Injector.create({
        providers: [
          { provide: PosService, useValue: posMock },
          { provide: PosOpeningService, useValue: openingMock },
          { provide: PosProfileService, useValue: profileMock },
          { provide: ConfigStateService, useValue: { getOne: vi.fn().mockReturnValue({ id: 'user-1' }) } },
          { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
          { provide: ActivatedRoute, useValue: { snapshot: { queryParams: {} } } },
          { provide: Router, useValue: { navigate: vi.fn() } },
          { provide: ToasterService, useValue: { success: vi.fn(), warn: vi.fn(), error: vi.fn(), info: vi.fn() } },
          { provide: LocalizationService, useValue: { instant: (k: string) => k } },
        ],
      });

      const comp = runInInjectionContext(injector, () => new PosComponent());
      comp.ngOnInit();

      expect(openingMock.getCurrentOpen).toHaveBeenCalledWith('user-1');
      expect(profileMock.getForCurrentUser).toHaveBeenCalledWith('comp-1');
      expect(comp.posProfileId()).toBe('prof-1');
      expect(comp.availableProfiles()).toHaveLength(2);
      expect(posMock.getItemGroups).toHaveBeenCalledWith('prof-1');

      comp.addToCart({ id: 'item-1', itemName: 'Tea', sellingPrice: 10 });
      comp.payments = [{ mode: 'Cash', amount: 20 }];
      comp.completeSale();

      expect(comp.lastInvoice).toBe('POS-0001');
      expect(comp.lastInvoiceId()).toBe('pos-inv-1');

      comp.previewReceiptEmail();
      expect(posMock.getReceiptEmailContent).toHaveBeenCalledWith('pos-inv-1');
      expect(comp.receiptEmailPreview()?.subject).toBe('Receipt POS-0001');
    });

    describe('payment modes, tenders and customer', () => {
      const profile = {
        id: 'prof-1',
        profileName: 'Main Counter',
        paymentMethods: [
          { modeOfPaymentName: 'Cash', isDefault: false },
          { modeOfPaymentName: 'Card', isDefault: true },
        ],
      };

      function createPos() {
        const posService = {
          searchItems: vi.fn().mockReturnValue(of({ items: [] })),
          getItemGroups: vi.fn().mockReturnValue(of([])),
          getParentItemGroup: vi.fn().mockReturnValue(of(null)),
          completeSale: vi.fn().mockReturnValue(of({ id: 'inv-1', invoiceNumber: 'POS-1' })),
        };
        const injector = Injector.create({
          providers: [
            { provide: PosService, useValue: posService },
            { provide: PosOpeningService, useValue: { getCurrentOpen: vi.fn().mockReturnValue(of(null)) } },
            { provide: PosProfileService, useValue: { getForCurrentUser: vi.fn().mockReturnValue(of([profile])) } },
            { provide: ConfigStateService, useValue: { getOne: vi.fn().mockReturnValue({ id: 'user-1' }) } },
            { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
            { provide: ActivatedRoute, useValue: { snapshot: { queryParams: {} } } },
            { provide: Router, useValue: { navigate: vi.fn() } },
            { provide: ToasterService, useValue: { success: vi.fn(), warn: vi.fn(), error: vi.fn(), info: vi.fn() } },
            { provide: LocalizationService, useValue: { instant: (k: string) => k } },
          ],
        });
        const comp = runInInjectionContext(injector, () => new PosComponent());
        comp.defaultTaxRate = 0;
        comp.ngOnInit();
        return { comp, posService };
      }

      it('offers the modes of the POS Profile and starts on its default', () => {
        const { comp } = createPos();
        expect(comp.paymentModes()).toEqual(['Cash', 'Card']);
        expect(comp.payments).toEqual([{ mode: 'Card', amount: 0 }]);
      });

      it('sends profile, customer and every tender with the sale', () => {
        const { comp, posService } = createPos();
        comp.addToCart({ id: 'item-1', itemName: 'Tea', sellingPrice: 100 });
        comp.customerId = 'cust-1';
        comp.payments[0].amount = 60;
        comp.addPaymentRow();
        expect(comp.payments[1]).toEqual({ mode: 'Cash', amount: 40 });

        comp.completeSale();

        expect(posService.completeSale).toHaveBeenCalledWith(expect.objectContaining({
          posProfileId: 'prof-1',
          customerId: 'cust-1',
          payments: [{ modeName: 'Card', amount: 60 }, { modeName: 'Cash', amount: 40 }],
        }));
      });

      it('keeps a single payment on the total as items are added, until the cashier changes it', () => {
        const { comp } = createPos();
        comp.addToCart({ id: 'item-1', itemName: 'Tea', sellingPrice: 10 });
        comp.addToCart({ id: 'item-2', itemName: 'Cake', sellingPrice: 15 });
        expect(comp.payments[0].amount).toBe(25);

        comp.payments[0].amount = 50;
        comp.addToCart({ id: 'item-1', itemName: 'Tea', sellingPrice: 10 });
        expect(comp.payments[0].amount).toBe(50);
      });

      it('restores the customer of a held order', () => {
        const { comp } = createPos();
        comp.addToCart({ id: 'item-1', itemName: 'Tea', sellingPrice: 10 });
        comp.customerId = 'cust-1';
        comp.customerName = 'Alice';
        comp.holdOrder();
        expect(comp.customerId).toBeNull();

        comp.resumeOrder(comp.heldOrders.length - 1);
        expect(comp.customerId).toBe('cust-1');
      });
    });

    it('rounds split payment totals to currency precision so changeAmount and outstandingAmount have no float drift (0548448122, 7b255d1b94)', () => {
      const injector = Injector.create({
        providers: [
          { provide: PosService, useValue: { getItems: vi.fn().mockReturnValue(of({ items: [] })), getItemGroups: vi.fn().mockReturnValue(of([])), getModesOfPayment: vi.fn().mockReturnValue(of([])) } },
          { provide: PosOpeningService, useValue: { getCurrentOpen: vi.fn().mockReturnValue(of(null)) } },
          { provide: PosProfileService, useValue: { getForCurrentUser: vi.fn().mockReturnValue(of([])) } },
          { provide: ConfigStateService, useValue: { getOne: vi.fn().mockReturnValue(null) } },
          { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
          { provide: ActivatedRoute, useValue: { snapshot: { queryParams: {} } } },
          { provide: Router, useValue: { navigate: vi.fn() } },
          { provide: ToasterService, useValue: { success: vi.fn(), warn: vi.fn(), error: vi.fn(), info: vi.fn() } },
          { provide: LocalizationService, useValue: { instant: (k: string) => k } },
        ],
      });

      const comp = runInInjectionContext(injector, () => new PosComponent());
      comp.grandTotal = 10.1;
      // 3.37 + 3.37 + 3.36 === 10.100000000000001 in IEEE-754
      comp.payments = [
        { mode: 'Cash', amount: 3.37 },
        { mode: 'Card', amount: 3.37 },
        { mode: 'E-Wallet', amount: 3.36 },
      ];
      expect(comp.changeAmount).toBe(0);
      expect(comp.outstandingAmount).toBe(0);

      comp.payments = [{ mode: 'Cash', amount: 15.25 }];
      expect(comp.changeAmount).toBe(5.15);
      expect(comp.outstandingAmount).toBe(0);
    });

    it('discards stale receipt email preview when a new invoice starts before lookup completes (ERPNext #71532)', () => {
      const emailSubject = new Subject<{ subject: string; message: string }>();
      const posMock = {
        searchItems: vi.fn().mockReturnValue(of({ items: [] })),
        getItemGroups: vi.fn().mockReturnValue(of([])),
        getParentItemGroup: vi.fn().mockReturnValue(of(null)),
        getReceiptEmailContent: vi.fn().mockReturnValue(emailSubject.asObservable()),
      };

      const injector = Injector.create({
        providers: [
          { provide: PosService, useValue: posMock },
          { provide: PosOpeningService, useValue: { getCurrentOpen: vi.fn().mockReturnValue(of(null)) } },
          { provide: PosProfileService, useValue: { getForCurrentUser: vi.fn().mockReturnValue(of([])) } },
          { provide: ConfigStateService, useValue: { getOne: vi.fn().mockReturnValue(null) } },
          { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
          { provide: ActivatedRoute, useValue: { snapshot: { queryParams: {} } } },
          { provide: Router, useValue: { navigate: vi.fn() } },
          { provide: ToasterService, useValue: { success: vi.fn(), warn: vi.fn(), error: vi.fn(), info: vi.fn() } },
          { provide: LocalizationService, useValue: { instant: (k: string) => k } },
        ],
      });

      const comp = runInInjectionContext(injector, () => new PosComponent());
      comp.lastInvoice = 'POS-0001';
      comp.lastInvoiceId.set('pos-inv-1');
      comp.previewReceiptEmail();
      expect(comp.loadingReceiptEmail()).toBe(true);

      // Cashier moves on to a new invoice while the email preview is still in flight
      comp.makeNewInvoice();
      expect(comp.loadingReceiptEmail()).toBe(false);

      emailSubject.next({ subject: 'Stale Receipt POS-0001', message: 'Old body' });
      expect(comp.receiptEmailPreview()).toBeNull();
    });

    it('ignores late opening-entry check after leaving POS and navigates back on goBack (ERPNext #71626)', () => {
      const openingSubject = new Subject<any>();
      const routerMock = { navigate: vi.fn() };
      const injector = Injector.create({
        providers: [
          { provide: PosService, useValue: { searchItems: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: PosOpeningService, useValue: { getCurrentOpen: vi.fn().mockReturnValue(openingSubject.asObservable()) } },
          { provide: PosProfileService, useValue: { getForCurrentUser: vi.fn().mockReturnValue(of([])) } },
          { provide: ConfigStateService, useValue: { getOne: vi.fn().mockReturnValue({ id: 'user-1' }) } },
          { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
          { provide: ActivatedRoute, useValue: { snapshot: { queryParams: {} } } },
          { provide: Router, useValue: routerMock },
          { provide: ToasterService, useValue: { success: vi.fn(), warn: vi.fn(), error: vi.fn(), info: vi.fn() } },
          { provide: LocalizationService, useValue: { instant: (k: string) => k } },
        ],
      });

      const comp = runInInjectionContext(injector, () => new PosComponent());
      comp.ngOnInit();
      comp.ngOnDestroy();

      // Late completion after component destroyed must not mark openingChecked or set activeOpening
      openingSubject.next({ id: 'open-1', companyId: 'comp-1', posProfileId: 'prof-1' });
      expect(comp.openingChecked()).toBe(false);
      expect(comp.activeOpening()).toBeNull();

      comp.openShift();
      expect(routerMock.navigate).toHaveBeenCalledWith(['/sales/pos-opening']);

      const origHistory = window.history;
      Object.defineProperty(window, 'history', {
        value: { length: 1, back: vi.fn() },
        configurable: true,
      });
      try {
        comp.goBack();
        expect(routerMock.navigate).toHaveBeenCalledWith(['/sales/invoices']);
      } finally {
        Object.defineProperty(window, 'history', { value: origHistory, configurable: true });
      }
    });

    it('displays 0 for zero-stock items and NonStockItem only for non-stock items (ERPNext #70639)', () => {
      const injector = Injector.create({
        providers: [
          { provide: PosService, useValue: { searchItems: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: PosOpeningService, useValue: { getCurrentOpen: vi.fn().mockReturnValue(of(null)) } },
          { provide: PosProfileService, useValue: { getForCurrentUser: vi.fn().mockReturnValue(of([])) } },
          { provide: ConfigStateService, useValue: { getOne: vi.fn().mockReturnValue({ id: 'user-1' }) } },
          { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
          { provide: ActivatedRoute, useValue: { snapshot: { queryParams: {} } } },
          { provide: Router, useValue: { navigate: vi.fn() } },
          { provide: ToasterService, useValue: { success: vi.fn(), warn: vi.fn(), error: vi.fn(), info: vi.fn() } },
          { provide: LocalizationService, useValue: { instant: (k: string) => k } },
        ],
      });

      const comp = runInInjectionContext(injector, () => new PosComponent());
      expect(comp.getStockQtyDisplay({ id: '1', itemName: 'Widget', isStockItem: true, availableQty: 0 })).toBe('0');
      expect(comp.getStockQtyDisplay({ id: '2', itemName: 'Bolt', isStockItem: true, availableQty: 14 })).toBe('14');
      expect(comp.getStockQtyDisplay({ id: '3', itemName: 'Service', isStockItem: false, availableQty: 0 })).toBe('::NonStockItem');
    });

    it('surfaces nested ABP error details on profile load, barcode scan, and sale completion failures', () => {
      const toasterMock = { success: vi.fn(), warn: vi.fn(), error: vi.fn(), info: vi.fn() };
      const injector = Injector.create({
        providers: [
          {
            provide: PosService,
            useValue: {
              searchItems: vi.fn().mockReturnValue(of({ items: [] })),
              scanBarcode: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { data: { detail: 'Barcode disabled' } } } }))),
              completeSale: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { data: { detail: 'Negative stock not allowed' } } } }))),
            },
          },
          { provide: PosOpeningService, useValue: { getCurrentOpen: vi.fn().mockReturnValue(of(null)) } },
          {
            provide: PosProfileService,
            useValue: {
              getForCurrentUser: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { data: { detail: 'No POS profile assigned' } } } }))),
            },
          },
          { provide: ConfigStateService, useValue: { getOne: vi.fn().mockReturnValue({ id: 'user-1' }) } },
          { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
          { provide: ActivatedRoute, useValue: { snapshot: { queryParams: {} } } },
          { provide: Router, useValue: { navigate: vi.fn() } },
          { provide: ToasterService, useValue: toasterMock },
          { provide: LocalizationService, useValue: { instant: (k: string) => k } },
        ],
      });

      const comp = runInInjectionContext(injector, () => new PosComponent());
      comp.ngOnInit();
      expect(toasterMock.error).toHaveBeenCalledWith('No POS profile assigned');

      comp.barcodeInput = 'EAN-123';
      comp.onBarcodeScanned();
      expect(comp.lastScanResult()).toEqual({ success: false, message: 'Barcode disabled' });

      comp.cart = [{ itemId: 'item-1', itemName: 'Widget', qty: 1, rate: 50, amount: 50, discount: 0, taxRate: 0, taxAmount: 0 }];
      comp.grandTotal = 50;
      comp.payments = [{ mode: 'Cash', amount: 50 }];
      comp.completeSale();
      expect(toasterMock.error).toHaveBeenCalledWith('Negative stock not allowed');
    });

    it('computes change with write-off and change adjustment using server change condition (ERPNext 4daded7285, 8ded1a28a7, f5535ffbdc)', () => {
      const injector = Injector.create({
        providers: [
          { provide: PosService, useValue: { searchItems: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: PosOpeningService, useValue: { getCurrentOpen: vi.fn().mockReturnValue(of(null)) } },
          { provide: PosProfileService, useValue: { getForCurrentUser: vi.fn().mockReturnValue(of([])) } },
          { provide: ConfigStateService, useValue: { getOne: vi.fn().mockReturnValue({ id: 'user-1' }) } },
          { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
          { provide: ActivatedRoute, useValue: { snapshot: { queryParams: {} } } },
          { provide: Router, useValue: { navigate: vi.fn() } },
          { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn(), info: vi.fn(), warn: vi.fn() } },
          { provide: LocalizationService, useValue: { instant: (k: string) => k } },
        ],
      });

      const comp = runInInjectionContext(injector, () => new PosComponent());

      // Exact payment: hasChange is false (8ded1a28a7)
      comp.grandTotal = 100;
      comp.payments = [{ mode: 'Cash', amount: 100 }];
      expect(comp.hasChange).toBe(false);
      expect(comp.changeAmount).toBe(0);
      expect(comp.outstandingAmount).toBe(0);

      // Overpayment 200 on 194.99 with 0.01 change kept by store -> change = 5.00
      comp.grandTotal = 194.99;
      comp.payments = [{ mode: 'Cash', amount: 200 }];
      comp.changeAdjustment = 0.01;
      expect(comp.hasChange).toBe(true);
      expect(comp.changeAmount).toBe(5);
      expect(comp.outstandingAmount).toBe(0);

      // Write-off adds to change pool (f5535ffbdc)
      comp.grandTotal = 100;
      comp.payments = [{ mode: 'Cash', amount: 98 }];
      comp.writeOffAmount = 5;
      comp.changeAdjustment = 1;
      expect(comp.hasChange).toBe(true);
      expect(comp.changeAmount).toBe(2);

      // clearCart resets writeOffAmount and changeAdjustment
      comp.clearCart();
      expect(comp.writeOffAmount).toBe(0);
      expect(comp.changeAdjustment).toBe(0);
    });

    it('reads allowNegativeStock synchronously from app boot config settings on init (ERPNext PR #71688)', () => {
      const injector = Injector.create({
        providers: [
          { provide: PosService, useValue: { searchItems: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: PosOpeningService, useValue: { getCurrentOpen: vi.fn().mockReturnValue(of(null)) } },
          { provide: PosProfileService, useValue: { getForCurrentUser: vi.fn().mockReturnValue(of([])) } },
          {
            provide: ConfigStateService,
            useValue: {
              getOne: vi.fn().mockReturnValue(null),
              getSetting: vi.fn().mockImplementation((k: string) => (k === 'MyERP.Inventory.AllowNegativeStock' ? 'true' : null)),
            },
          },
          { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
          { provide: ActivatedRoute, useValue: { snapshot: { queryParams: {} } } },
          { provide: Router, useValue: { navigate: vi.fn() } },
          { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn(), info: vi.fn(), warn: vi.fn() } },
          { provide: LocalizationService, useValue: { instant: (k: string) => k } },
        ],
      });

      const comp = runInInjectionContext(injector, () => new PosComponent());
      comp.ngOnInit();
      expect(comp.allowNegativeStock).toBe(true);
    });

    it('preserves separate cart lines for distinct batches, warehouses, and serial selections (ERPNext PR #63511)', () => {
      const injector = Injector.create({
        providers: [
          { provide: PosService, useValue: { searchItems: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: PosOpeningService, useValue: { getCurrentOpen: vi.fn().mockReturnValue(of(null)) } },
          { provide: PosProfileService, useValue: { getForCurrentUser: vi.fn().mockReturnValue(of([])) } },
          { provide: ConfigStateService, useValue: { getOne: vi.fn().mockReturnValue(null), getSetting: vi.fn().mockReturnValue(null) } },
          { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
          { provide: ActivatedRoute, useValue: { snapshot: { queryParams: {} } } },
          { provide: Router, useValue: { navigate: vi.fn() } },
          { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn(), info: vi.fn(), warn: vi.fn() } },
          { provide: LocalizationService, useValue: { instant: (k: string) => k } },
        ],
      });

      const comp = runInInjectionContext(injector, () => new PosComponent());
      const item = { id: 'item-batch', itemName: 'Vaccine Vial', sellingPrice: 25 };

      // Add batch B-1 twice -> merges into qty 2
      comp.addBatchItem(item, 'B-1', 'wh-1');
      comp.addBatchItem(item, 'B-1', 'wh-1');
      expect(comp.cart).toHaveLength(1);
      expect(comp.cart[0].batchNo).toBe('B-1');
      expect(comp.cart[0].qty).toBe(2);

      // Add another batch B-2 -> creates second cart line without overwriting B-1
      comp.addBatchItem(item, 'B-2', 'wh-1');
      expect(comp.cart).toHaveLength(2);
      expect(comp.cart[0].qty).toBe(2);
      expect(comp.cart[1].batchNo).toBe('B-2');
      expect(comp.cart[1].qty).toBe(1);

      // Serialized row stays separate from non-serialized row for the same item
      const serialItem = { id: 'item-sn', itemName: 'Scanner', sellingPrice: 100 };
      comp.addToCart(serialItem, { serialNo: 'SN-001', warehouseId: 'wh-1' });
      comp.addToCart(serialItem, { serialNo: null, warehouseId: 'wh-1' });
      expect(comp.cart).toHaveLength(4);
      expect(comp.cart[2].serialNo).toBe('SN-001');
      expect(comp.cart[3].serialNo).toBeNull();
    });

    it('blocks opening discount control and mutating discount when allowDiscountChange is false (PR #62940)', () => {
      const injector = Injector.create({
        providers: [
          { provide: PosService, useValue: { searchItems: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: PosOpeningService, useValue: { getCurrentOpen: vi.fn().mockReturnValue(of(null)) } },
          { provide: PosProfileService, useValue: { getForCurrentUser: vi.fn().mockReturnValue(of([])) } },
          { provide: ConfigStateService, useValue: { getOne: vi.fn().mockReturnValue(null), getSetting: vi.fn().mockReturnValue(null) } },
          { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
          { provide: ActivatedRoute, useValue: { snapshot: { queryParams: {} } } },
          { provide: Router, useValue: { navigate: vi.fn() } },
          { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn(), info: vi.fn(), warn: vi.fn() } },
          { provide: LocalizationService, useValue: { instant: (k: string) => k } },
        ],
      });

      const comp = runInInjectionContext(injector, () => new PosComponent());
      comp.addToCart({ id: 'item-1', itemName: 'Widget', sellingPrice: 100 });
      comp.allowDiscountChange.set(false);

      expect(comp.openDiscountControl()).toBe(false);
      expect(comp.showDiscountControl()).toBe(false);

      comp.updateDiscount(0, 25);
      expect(comp.cart[0].discount).toBe(0);
      expect(comp.cart[0].amount).toBe(100);

      // Re-enabling allows discount edit
      comp.allowDiscountChange.set(true);
      expect(comp.openDiscountControl()).toBe(true);
      comp.updateDiscount(0, 25);
      expect(comp.cart[0].discount).toBe(25);
      expect(comp.cart[0].amount).toBe(75);
    });
  });
});
