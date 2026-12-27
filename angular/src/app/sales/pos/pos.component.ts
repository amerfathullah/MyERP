import { CompanyCurrencyPipe } from '../../shared/pipes/company-currency.pipe';
import { Component, inject, OnInit, OnDestroy, signal, computed, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { ConfigStateService, LocalizationPipe, LocalizationService } from '@abp/ng.core';
import { PageModule } from '@abp/ng.components/page';
import { ToasterService } from '@abp/ng.theme.shared';
import { PosService } from '../../proxy/sales/pos.service';
import { PosOpeningService } from '../../proxy/sales/pos-opening.service';
import { PosProfileService } from '../../proxy/sales/pos-profile.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { LoyaltyProgramService } from '../../proxy/sales/loyalty-program.service';
import type { CustomerDto, CustomerLoyaltyDetailsDto, PosItemDto, ParentItemGroupDto, PosOpeningDto, PosProfileDto, PosReceiptEmailContentDto } from '../../proxy/sales/models';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { LinkPickerComponent } from '../../shared/components/link-picker/link-picker.component';
import { debounceTime, map, Observable, of, Subject } from 'rxjs';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

interface CartItem {
  itemId: string;
  itemName: string;
  qty: number;
  rate: number;
  amount: number;
  discount: number;
  taxRate: number;
  taxAmount: number;
  batchNo?: string | null;
  serialNo?: string | null;
  warehouseId?: string | null;
  uom?: string | null;
}

interface PaymentRow {
  mode: string;
  amount: number;
}

interface HeldOrder {
  id: string;
  customer: string;
  customerId?: string | null;
  items: CartItem[];
  payments: PaymentRow[];
  heldAt: Date;
}

@Component({
  selector: 'app-pos',
  standalone: true,
  imports: [CompanyCurrencyPipe, CommonModule, FormsModule, PageModule, LocalizationPipe, LinkPickerComponent],
  templateUrl: './pos.component.html',
  changeDetection: ChangeDetectionStrategy.Eager,
  styleUrls: ['./pos.component.scss'],
})
export class PosComponent implements OnInit, OnDestroy {
  private posService = inject(PosService);
  private posOpeningService = inject(PosOpeningService);
  private posProfileService = inject(PosProfileService);
  private customerService = inject(CustomerService, { optional: true });
  private loyaltyProgramService = inject(LoyaltyProgramService, { optional: true });
  private configState = inject(ConfigStateService);
  private companyContext = inject(CompanyContextService);
  private route = inject(ActivatedRoute);
  private router = inject(Router);
  private toaster = inject(ToasterService);
  private localization = inject(LocalizationService);

  private destroyed = false;

  // Search & Items
  searchQuery = '';
  items = signal<PosItemDto[]>([]);
  itemGroups = signal<ParentItemGroupDto[]>([]);
  selectedItemGroupId = signal<string | null>(null);
  posProfileId = signal<string | null>(null);
  availableProfiles = signal<PosProfileDto[]>([]);
  selectedProfile = computed(() => this.availableProfiles().find(p => p.id === this.posProfileId()) ?? null);
  activeOpening = signal<PosOpeningDto | null>(null);
  openingChecked = signal(false);
  private searchSubject = new Subject<string>();
  private searchEpoch = 0;

  // Cart
  cart: CartItem[] = [];
  netTotal = 0;
  taxTotal = 0;
  discountTotal = 0;
  grandTotal = 0;
  /** Honors POS Profile discount control per ERPNext PR #62940 (pos_item_cart.js). */
  allowDiscountChange = signal<boolean>(true);
  showDiscountControl = signal<boolean>(false);

  // Payment
  payments: PaymentRow[] = [{ mode: 'Cash', amount: 0 }];
  writeOffAmount = 0;
  changeAdjustment = 0;
  selectedPaymentMode = signal<string>('');
  totalPaid = computed(() => this.payments.reduce((s, p) => s + (p.amount || 0), 0));

  // Customer & Loyalty
  customerId: string | null = null;
  customerName = '';
  customerLoyalty = signal<CustomerLoyaltyDetailsDto | null>(null);
  loyaltyPointsToRedeem = 0;
  customerSearchFn = (filter: string): Observable<CustomerDto[]> =>
    this.customerService?.getList({ filter, companyId: this.companyId || undefined, skipCount: 0, maxResultCount: 20, sorting: '' } as any)
      .pipe(map(res => res.items ?? [])) ?? of([]);
  customerGetByIdFn = (id: string): Observable<CustomerDto | null> => this.customerService?.get(id) ?? of(null);
  customerDisplayFn = (c: CustomerDto | null) => c?.name ?? '';

  // State
  isProcessing = false;
  allowNegativeStock = false;
  lastInvoice: string | null = null;
  lastInvoiceId = signal<string | null>(null);
  receiptEmailPreview = signal<PosReceiptEmailContentDto | null>(null);
  loadingReceiptEmail = signal(false);
  companyId = '';

  // Hold / Resume
  heldOrders: HeldOrder[] = [];
  showHeldOrders = false;

  // Tax rate from settings (SST for Malaysia)
  defaultTaxRate = 6; // SST 6% — should come from company settings

  /** Payment modes set up on the POS Profile; plain cash when it has none. */
  paymentModes = computed<string[]>(() => {
    const names = (this.selectedProfile()?.paymentMethods ?? [])
      .map(m => m.modeOfPaymentName)
      .filter((name): name is string => !!name);
    return names.length > 0 ? names : ['Cash'];
  });
  private defaultPaymentMode = computed(() =>
    this.selectedProfile()?.paymentMethods?.find(m => m.isDefault)?.modeOfPaymentName ?? this.paymentModes()[0]);

  /**
   * Per ERPNext PR #71688 (pos_controller.js): read allow_negative_stock synchronously from
   * application boot configuration instead of issuing an extra RPC lookup on POS init.
   */
  resolveAllowNegativeStockFromConfig(): boolean {
    const raw: unknown = this.configState.getSetting?.('MyERP.Inventory.AllowNegativeStock')
      ?? this.configState.getOne?.('setting')?.values?.['MyERP.Inventory.AllowNegativeStock'];
    const normalized = String(raw ?? '').trim().toLowerCase();
    return normalized === 'true' || normalized === '1';
  }

  ngOnInit(): void {
    this.allowNegativeStock = this.resolveAllowNegativeStockFromConfig();
    this.companyId = this.companyContext.currentCompanyId() ?? '';
    const profileId = this.route.snapshot.queryParams['posProfileId'] || null;
    this.posProfileId.set(profileId);
    if (profileId) {
      this.initProfileFilters(profileId);
    }

    const userId = this.configState.getOne('currentUser')?.id;
    if (userId) {
      this.posOpeningService.getCurrentOpen(userId).subscribe({
        next: (opening) => {
          // Per ERPNext PR #71626: ignore late shift-check completion if user already left POS
          if (this.destroyed) return;
          this.activeOpening.set(opening ?? null);
          this.openingChecked.set(true);
          if (opening?.companyId && !this.companyId) {
            this.companyId = opening.companyId;
          }
          if (!this.posProfileId() && opening?.posProfileId) {
            this.selectPosProfile(opening.posProfileId);
          }
          this.loadUserProfiles();
        },
        error: (err: any) => {
          if (this.destroyed) return;
          this.openingChecked.set(true);
          this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData'));
          this.loadUserProfiles();
        },
      });
    } else {
      this.openingChecked.set(true);
      this.loadUserProfiles();
    }

    this.loadItems();

    this.searchSubject.pipe(debounceTime(300)).subscribe(() => {
      this.loadItems();
    });

    // Load held orders from session storage
    const saved = sessionStorage.getItem('pos_held_orders');
    if (saved) this.heldOrders = JSON.parse(saved);
  }

  ngOnDestroy(): void {
    this.destroyed = true;
    this.searchSubject.complete();
  }

  /** Per ERPNext PR #71626: let cashier leave POS via browser history or fallback to Selling. */
  goBack(): void {
    if (typeof window !== 'undefined' && window.history.length > 1) {
      window.history.back();
    } else {
      this.router.navigate(['/sales/invoices']);
    }
  }

  openShift(): void {
    this.router.navigate(['/sales/pos-opening']);
  }

  private loadUserProfiles(): void {
    if (!this.companyId) return;
    this.posProfileService.getForCurrentUser(this.companyId).subscribe({
      next: (profiles) => {
        const list = profiles ?? [];
        this.availableProfiles.set(list);
        if (!this.posProfileId() && list.length > 0 && list[0].id) {
          this.selectPosProfile(list[0].id);
        }
        this.syncPaymentModes();
      },
      error: (err: any) => this.toaster.error(
        extractAbpErrorMessage(err, '::FailedToLoadData')),
    });
  }

  /** Puts an untouched payment on the profile's default mode, and moves others off modes it does not accept. */
  private syncPaymentModes(): void {
    const untouched = this.payments.length === 1 && this.cart.length === 0;
    for (const payment of this.payments) {
      if (untouched || !this.paymentModes().includes(payment.mode)) payment.mode = this.defaultPaymentMode();
    }
    this.selectedPaymentMode.set('');
  }

  selectPosProfile(profileId: string | null): void {
    this.posProfileId.set(profileId);
    this.syncPaymentModes();
    this.selectedItemGroupId.set(null);
    if (profileId) {
      this.initProfileFilters(profileId);
    } else {
      this.itemGroups.set([]);
    }
    this.loadItems();
  }

  private initProfileFilters(profileId: string): void {
    this.posService.getItemGroups(profileId).subscribe((groups) => {
      this.itemGroups.set(groups ?? []);
    });
    // Deterministic default item group via LCA (PR #59720)
    this.posService.getParentItemGroup(profileId).subscribe((parent) => {
      if (parent?.id && parent.id !== '00000000-0000-0000-0000-000000000000') {
        this.selectedItemGroupId.set(parent.id);
        this.loadItems();
      }
    });
  }

  selectItemGroup(id: string | null): void {
    this.selectedItemGroupId.set(id);
    this.loadItems();
  }

  loadItems(): void {
    const epoch = ++this.searchEpoch;
    this.posService.searchItems({
      search: this.searchQuery,
      posProfileId: this.posProfileId() ?? undefined,
      itemGroupId: this.selectedItemGroupId() ?? undefined,
      maxResultCount: 30
    }).subscribe((result) => {
      if (epoch === this.searchEpoch) {
        this.items.set(result.items ?? []);
      }
    });
  }

  onSearchChange(query: string): void {
    this.searchSubject.next(query);
  }

  addToCart(
    item: PosItemDto,
    options?: {
      batchNo?: string | null;
      serialNo?: string | null;
      warehouseId?: string | null;
      uom?: string | null;
      hasBatchNo?: boolean;
    },
  ): void {
    const rate = item.sellingPrice ?? 0;
    const batchNo = options?.batchNo ?? null;
    const serialNo = options?.serialNo && options.serialNo !== 'null' ? options.serialNo : null;
    const warehouseId = options?.warehouseId ?? null;
    const uom = options?.uom ?? null;
    const hasBatchNo = options?.hasBatchNo ?? Boolean(batchNo);

    // Per ERPNext PR #60580 & PR #63511: preserve separate cart lines for distinct batch/warehouse/serial selections
    const existing = this.cart.find(c =>
      c.itemId === item.id
      && Math.abs(c.rate - rate) < 0.001
      && (!hasBatchNo || (c.batchNo ?? null) === batchNo)
      && (!warehouseId || (c.warehouseId ?? null) === warehouseId)
      && (!uom || (c.uom ?? null) === uom)
      && Boolean(c.serialNo) === Boolean(serialNo),
    );
    if (existing) {
      existing.qty++;
      if (serialNo) {
        existing.serialNo = existing.serialNo ? `${existing.serialNo}\n${serialNo}` : serialNo;
      }
      existing.amount = existing.qty * existing.rate * (1 - existing.discount / 100);
      existing.taxAmount = existing.amount * existing.taxRate / 100;
    } else {
      const taxRate = this.defaultTaxRate;
      this.cart.push({
        itemId: item.id!,
        itemName: item.itemName!,
        qty: 1,
        rate,
        amount: rate,
        discount: 0,
        taxRate,
        taxAmount: rate * taxRate / 100,
        batchNo,
        serialNo,
        warehouseId,
        uom,
      });
    }
    this.recalculate();
  }

  /**
   * Adds another batch of an existing batch-tracked item as a separate cart row
   * per ERPNext PR #63511 (<c>pos_controller.js: add_batch_item</c>).
   */
  addBatchItem(item: PosItemDto, batchNo: string, warehouseId?: string | null, uom?: string | null): void {
    if (!batchNo) return;
    this.addToCart(item, { batchNo, warehouseId: warehouseId ?? null, uom: uom ?? null, hasBatchNo: true });
  }

  removeFromCart(index: number): void {
    this.cart.splice(index, 1);
    this.recalculate();
  }

  updateQty(index: number, qty: number): void {
    if (qty <= 0) { this.removeFromCart(index); return; }
    const item = this.cart[index];
    item.qty = qty;
    item.amount = qty * item.rate * (1 - item.discount / 100);
    item.taxAmount = item.amount * item.taxRate / 100;
    this.recalculate();
  }

  /**
   * Opens the invoice/cart discount control only when POS Profile permits discount changes
   * per ERPNext PR #62940 (pos_item_cart.js: show_discount_control / highlight_checkout_btn).
   */
  openDiscountControl(): boolean {
    if (!this.allowDiscountChange()) {
      this.showDiscountControl.set(false);
      return false;
    }
    this.showDiscountControl.set(true);
    return true;
  }

  updateDiscount(index: number, discount: number): void {
    if (!this.allowDiscountChange()) {
      return;
    }
    const item = this.cart[index];
    item.discount = Math.min(100, Math.max(0, discount));
    item.amount = item.qty * item.rate * (1 - item.discount / 100);
    item.taxAmount = item.amount * item.taxRate / 100;
    this.recalculate();
  }

  recalculate(): void {
    const round2 = (v: number) => Math.round((v + Number.EPSILON) * 100) / 100;
    const previousTotal = this.grandTotal;
    this.netTotal = round2(this.cart.reduce((s, c) => s + c.amount, 0));
    this.taxTotal = round2(this.cart.reduce((s, c) => s + c.taxAmount, 0));
    this.discountTotal = round2(this.cart.reduce((s, c) => s + (c.qty * c.rate - c.amount), 0));
    this.grandTotal = round2(this.netTotal + this.taxTotal);

    // Keep a single payment row on the net payable total until the cashier types another amount
    const payable = this.payableAfterLoyalty;
    if (this.payments.length === 1 && (this.payments[0].amount === 0 || this.payments[0].amount === previousTotal)) {
      this.payments[0].amount = payable;
    }
  }

  onCustomerSelected(customer: CustomerDto | null): void {
    this.customerName = customer?.name ?? '';
    this.loyaltyPointsToRedeem = 0;
    const custId = customer?.id ?? this.customerId;
    if (!custId) {
      this.customerLoyalty.set(null);
      return;
    }
    this.loyaltyProgramService?.getCustomerProgramDetails(custId, this.companyId || undefined).subscribe({
      next: details => this.customerLoyalty.set(details?.isEnrolled ? details : null),
      error: () => this.customerLoyalty.set(null),
    });
  }

  onLoyaltyPointsChange(points: number): void {
    const maxPts = this.customerLoyalty()?.availablePoints ?? 0;
    const clamped = Math.max(0, Math.min(Math.floor(Number(points) || 0), maxPts));
    this.loyaltyPointsToRedeem = clamped;
    if (this.payments.length === 1) {
      this.payments[0].amount = this.payableAfterLoyalty;
    }
  }

  get loyaltyRedemptionAmount(): number {
    const pts = this.loyaltyPointsToRedeem || 0;
    const factor = this.customerLoyalty()?.redemptionFactor ?? 0;
    if (pts <= 0 || factor <= 0) return 0;
    return Math.min(this.round2(this.grandTotal), this.round2(pts * factor));
  }

  get payableAfterLoyalty(): number {
    const remaining = this.round2(this.grandTotal - this.loyaltyRedemptionAmount);
    return remaining > 0 ? remaining : 0;
  }

  // Payment methods
  selectPaymentMode(mode: string): void {
    this.selectedPaymentMode.set(mode);
    if (this.payments.length > 0) {
      this.payments[0].mode = mode;
    }
  }

  addPaymentRow(): void {
    const unused = this.paymentModes().find(mode => !this.payments.some(p => p.mode === mode));
    this.payments.push({ mode: unused ?? this.defaultPaymentMode(), amount: this.outstandingAmount });
  }

  removePaymentRow(index: number): void {
    if (this.payments.length > 1) this.payments.splice(index, 1);
  }

  private round2(value: number): number {
    return Math.round((value + Number.EPSILON) * 100) / 100;
  }

  /** Per ERPNext commits 4daded7285, 8ded1a28a7, f5535ffbdc: change exists only when paid + write-off strictly exceeds payable total. */
  get hasChange(): boolean {
    const paid = this.round2(this.payments.reduce((s, p) => s + (p.amount || 0), 0));
    const total = this.payableAfterLoyalty;
    return this.round2(paid + (this.writeOffAmount || 0)) > total;
  }

  /** Per ERPNext commits 0548448122, 7b255d1b94, 4daded7285: compare rounded split payment + write-off against payable total and deduct change adjustment. */
  get changeAmount(): number {
    if (!this.hasChange) return 0;
    const paid = this.round2(this.payments.reduce((s, p) => s + (p.amount || 0), 0));
    const total = this.payableAfterLoyalty;
    return this.round2(paid + (this.writeOffAmount || 0) - total - (this.changeAdjustment || 0));
  }

  get outstandingAmount(): number {
    if (this.hasChange) return 0;
    const paid = this.round2(this.payments.reduce((s, p) => s + (p.amount || 0), 0));
    const total = this.payableAfterLoyalty;
    const remaining = this.round2(total - paid - (this.writeOffAmount || 0));
    return remaining > 0 ? remaining : 0;
  }

  // Hold / Resume
  holdOrder(): void {
    if (this.cart.length === 0) return;
    const order: HeldOrder = {
      id: Date.now().toString(36),
      customer: this.customerName || 'Walk-in',
      customerId: this.customerId,
      items: [...this.cart],
      payments: [...this.payments],
      heldAt: new Date(),
    };
    this.heldOrders.push(order);
    sessionStorage.setItem('pos_held_orders', JSON.stringify(this.heldOrders));
    this.makeNewInvoice();
    this.toaster.info('::OrderHeld');
  }

  resumeOrder(index: number): void {
    const order = this.heldOrders[index];
    this.cart = [...order.items];
    this.payments = [...order.payments];
    this.selectedPaymentMode.set(this.payments[0]?.mode ?? '');
    this.customerName = order.customer;
    this.customerId = order.customerId ?? null;
    this.grandTotal = 0;
    this.heldOrders.splice(index, 1);
    sessionStorage.setItem('pos_held_orders', JSON.stringify(this.heldOrders));
    this.showHeldOrders = false;
    this.recalculate();
  }

  deleteHeldOrder(index: number): void {
    this.heldOrders.splice(index, 1);
    sessionStorage.setItem('pos_held_orders', JSON.stringify(this.heldOrders));
  }

  makeNewInvoice(): void {
    this.clearCart();
    this.lastInvoice = null;
    this.lastInvoiceId.set(null);
    this.loadingReceiptEmail.set(false);
    this.receiptEmailPreview.set(null);
    this.loadItems();
  }

  previewReceiptEmail(): void {
    const invoiceId = this.lastInvoiceId();
    if (!invoiceId) return;
    this.loadingReceiptEmail.set(true);
    this.posService.getReceiptEmailContent(invoiceId).subscribe({
      next: (content) => {
        // Per ERPNext PR #71532: discard stale response if a newer invoice replaced this one
        if (this.destroyed || this.lastInvoiceId() !== invoiceId) return;
        this.loadingReceiptEmail.set(false);
        this.receiptEmailPreview.set(content ?? null);
      },
      error: (err: any) => {
        if (this.destroyed || this.lastInvoiceId() !== invoiceId) return;
        this.loadingReceiptEmail.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      },
    });
  }

  closeReceiptEmailPreview(): void {
    this.receiptEmailPreview.set(null);
  }

  clearCart(): void {
    this.cart = [];
    this.payments = [{ mode: this.defaultPaymentMode(), amount: 0 }];
    this.writeOffAmount = 0;
    this.changeAdjustment = 0;
    this.selectedPaymentMode.set('');
    this.customerId = null;
    this.customerName = '';
    this.customerLoyalty.set(null);
    this.loyaltyPointsToRedeem = 0;
    this.netTotal = 0;
    this.taxTotal = 0;
    this.discountTotal = 0;
    this.grandTotal = 0;
  }

  // Barcode Scanner
  barcodeInput = '';
  barcodeScanning = signal(false);
  lastScanResult = signal<{ success: boolean; message: string } | null>(null);

  onBarcodeScanned(): void {
    const barcode = this.barcodeInput.trim();
    if (!barcode) return;
    this.barcodeScanning.set(true);
    this.lastScanResult.set(null);
    this.posService.scanBarcode({ barcode, companyId: this.companyId || undefined } as any).subscribe({
      next: (result: any) => {
        this.barcodeScanning.set(false);
        if (result?.itemId) {
          const item: PosItemDto = { id: result.itemId, itemName: result.itemName, itemCode: result.itemCode, sellingPrice: result.rate ?? 0 };
          this.addToCart(item);
          this.lastScanResult.set({ success: true, message: result.itemName ?? barcode });
        } else {
          this.lastScanResult.set({ success: false, message: this.localization.instant('::ItemNotFound') });
          this.toaster.warn('::ItemNotFound');
        }
        this.barcodeInput = '';
      },
      error: (err: any) => {
        this.barcodeScanning.set(false);
        const msg = extractAbpErrorMessage(err, this.localization.instant('::ScanFailed'));
        this.lastScanResult.set({ success: false, message: msg });
        this.barcodeInput = '';
      },
    });
  }

  /**
   * Per ERPNext PR #70639: display numeric quantity (including "0") for stock items,
   * and only show "Non stock item" when isStockItem is explicitly false.
   */
  getStockQtyDisplay(item: PosItemDto): string {
    if (item.isStockItem === false) {
      return this.localization.instant('::NonStockItem');
    }
    const qty = item.availableQty ?? 0;
    return String(qty);
  }

  onBarcodeKeydown(event: KeyboardEvent): void {
    if (event.key === 'Enter') {
      event.preventDefault();
      this.onBarcodeScanned();
    }
  }

  completeSale(): void {
    if (this.cart.length === 0) {
      this.toaster.warn('::CartIsEmpty');
      return;
    }

    if (this.outstandingAmount > 0.01) {
      this.toaster.warn('::PaymentAmountLessThanTotal');
      return;
    }

    this.isProcessing = true;
    this.posService.completeSale({
      companyId: this.companyId,
      customerId: this.customerId || undefined,
      posProfileId: this.posProfileId() || undefined,
      items: this.cart.map(c => ({
        itemId: c.itemId,
        description: c.itemName,
        quantity: c.qty,
        unitPrice: c.rate,
        discountPercentage: c.discount,
        taxAmount: c.taxAmount,
      })),
      payments: this.payments
        .filter(p => p.amount > 0)
        .map(p => ({ modeName: p.mode, amount: p.amount })),
      paymentMethod: this.payments[0]?.mode ?? 'Cash',
      amountReceived: this.payments.reduce((s, p) => s + (p.amount || 0), 0),
      loyaltyPointsToRedeem: this.loyaltyPointsToRedeem > 0 ? this.loyaltyPointsToRedeem : 0,
    }).subscribe({
      next: (result) => {
        this.isProcessing = false;
        this.lastInvoice = result.invoiceNumber ?? null;
        this.lastInvoiceId.set(result.id ?? null);
        this.loadingReceiptEmail.set(false);
        this.receiptEmailPreview.set(null);
        this.toaster.success(this.localization.instant('::SaleCompleted'));
        this.clearCart();
        this.loadItems();
      },
      error: (err) => {
        this.isProcessing = false;
        this.toaster.error(extractAbpErrorMessage(err, '::SaleFailed'));
      },
    });
  }
}
