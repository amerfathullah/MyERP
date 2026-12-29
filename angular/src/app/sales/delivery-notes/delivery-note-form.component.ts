import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe, LocalizationService } from '@abp/ng.core';
import { ReactiveFormsModule, FormBuilder, FormArray, Validators } from '@angular/forms';
import { Router, ActivatedRoute } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { DeliveryNoteService } from '../../proxy/sales/delivery-note.service';
import { SalesInvoiceService } from '../../proxy/sales/sales-invoice.service';
import { SalesOrderService } from '../../proxy/sales/sales-order.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { WarehouseService } from '../../proxy/inventory/warehouse.service';
import { CompanyService } from '../../proxy/core/company.service';
import { ItemService } from '../../proxy/inventory/item.service';
import { PickListService } from '../../proxy/inventory/pick-list.service';
import { BatchService } from '../../proxy/inventory/batch.service';
import type { AutoPickedBatchAllocationDto } from '../../proxy/inventory/models';
import type { SalesOrderDto } from '../../proxy/sales/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';
import { todayLocalDate } from '../../shared/utils/date-defaults.util';

import { AutoValidationDirective } from '../../shared/directives/auto-validation.directive';
import { SaveShortcutDirective } from '../../shared/directives/save-shortcut.directive';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { StockAvailabilityComponent } from '../../shared/components/stock-availability/stock-availability.component';
import { BatchExpiryWarningComponent } from '../../shared/components/batch-expiry-warning/batch-expiry-warning.component';
import { ShortIdPipe } from '../../shared/pipes/short-id.pipe';

@Component({
  selector: 'app-delivery-note-form',
  standalone: true,
  imports: [
    ShortIdPipe,
    AutoValidationDirective, SaveShortcutDirective, StockAvailabilityComponent, BatchExpiryWarningComponent, CommonModule, PageModule, LocalizationPipe, ReactiveFormsModule],
  templateUrl: './delivery-note-form.component.html',
  changeDetection: ChangeDetectionStrategy.Eager,
  styleUrls: ['./delivery-note-form.component.scss'],
})
export class DeliveryNoteFormComponent implements OnInit {
  private fb = inject(FormBuilder);
  private router = inject(Router);
  private route = inject(ActivatedRoute);
  private service = inject(DeliveryNoteService);
  private customerService = inject(CustomerService);
  private warehouseService = inject(WarehouseService);
  private companyService = inject(CompanyService);
  private companyContext = inject(CompanyContextService);
  private itemService = inject(ItemService);
  private soService = inject(SalesOrderService);
  private salesInvoiceService = inject(SalesInvoiceService, { optional: true });
  private toaster = inject(ToasterService);
  private l = inject(LocalizationService);
  private pickListService = inject(PickListService);
  private batchService = inject(BatchService);

  customers = signal<any[]>([]);
  warehouses = signal<any[]>([]);
  private allWarehouses: any[] = [];
  companies = signal<any[]>([]);
  availableItems = signal<any[]>([]);
  availableSOs = signal<SalesOrderDto[]>([]);
  availablePickLists = signal<any[]>([]);
  isLoadingSOItems = signal(false);
  isLoadingPickListItems = signal(false);
  isAutoPickingBatches = signal(false);
  pickedBatches = signal<Record<number, AutoPickedBatchAllocationDto>>({});

  form = this.fb.group({
    companyId: ['', Validators.required],
    customerId: ['', Validators.required],
    postingDate: [todayLocalDate(), Validators.required],
    salesOrderId: [''],
    warehouseId: ['', Validators.required],
    currencyCode: [this.companyContext.currentCurrency?.() || 'MYR'],
    exchangeRate: [1],
    isReturn: [false],
    returnAgainstId: [''],
    items: this.fb.array([]),
  });

  isEditMode = false;
  isReturn = false;
  entityId: string | null = null;

  private applyCompanyWarehouseFilter(): void {
    const companyId = this.form?.get('companyId')?.value || this.companyContext?.currentCompanyId?.() || '';
    if (!companyId) {
      this.warehouses.set(this.allWarehouses);
      return;
    }
    this.warehouses.set(this.allWarehouses.filter((w: any) => !w.companyId || w.companyId === companyId));
  }

  private loadWarehouses(companyId?: string | null): void {
    const cid = companyId || this.form?.get('companyId')?.value || this.companyContext?.currentCompanyId?.() || undefined;
    this.warehouseService.getList({ companyId: cid, skipCount: 0, maxResultCount: 200, sorting: '' } as any).subscribe(
      res => {
        this.allWarehouses = (res.items ?? []).filter((w: any) => !w.isGroup);
        this.applyCompanyWarehouseFilter();
      }
    );
  }

  private loadItems(companyId?: string | null): void {
    const cid = companyId || this.form?.get('companyId')?.value || this.companyContext?.currentCompanyId?.() || undefined;
    this.itemService.getList({ companyId: cid, skipCount: 0, maxResultCount: 500, sorting: '' }).subscribe(
      res => this.availableItems.set(res.items ?? [])
    );
  }

  get items(): FormArray { return this.form.get('items') as FormArray; }

  ngOnInit(): void {
    this.customerService.getList({ skipCount: 0, maxResultCount: 200, sorting: '' }).subscribe(
      res => this.customers.set(res.items ?? [])
    );
    this.loadWarehouses(this.form.get('companyId')?.value);
    this.loadItems(this.form.get('companyId')?.value);
    this.form.get('companyId')?.valueChanges.subscribe((cid) => {
      this.loadWarehouses(cid);
      this.loadItems(cid);
    });
    this.companyService.getList({ skipCount: 0, maxResultCount: 100, sorting: '' }).subscribe(
      res => this.companies.set(res.items ?? [])
    );
    this.loadPickLists();
    this.entityId = this.route.snapshot.paramMap.get('id');
    this.isEditMode = !!this.entityId;

    // Auto-set companyId from company context for new documents
    if (!this.isEditMode && !this.form?.get?.('companyId')?.value) {
      const cid = this.companyContext.currentCompanyId();
      if (cid) this.form.patchValue({ companyId: cid });
    }

    if (this.isEditMode) {
      this.service.get(this.entityId!).subscribe((dn) => {
        this.form.patchValue({
          companyId: dn.companyId,
          customerId: dn.customerId,
          postingDate: dn.postingDate,
          salesOrderId: dn.salesOrderId,
          warehouseId: dn.warehouseId,
          currencyCode: dn.currencyCode || this.companyContext.currentCurrency?.() || 'MYR',
          exchangeRate: dn.exchangeRate && dn.exchangeRate > 0 ? dn.exchangeRate : 1,
        });
        dn.items?.forEach((item: any) => this.addItemRow(item));
      });
    }

    // Handle return creation or quick-create from Sales Invoice / Customer
    const qp = this.route.snapshot?.queryParams ?? {};
    const returnAgainst = qp['returnAgainst'];
    const qSalesInvoiceId = this.route.snapshot?.queryParamMap?.get('salesInvoiceId') ?? qp['salesInvoiceId'];
    const qCustomerId = this.route.snapshot?.queryParamMap?.get('customerId') ?? qp['customerId'];
    if (returnAgainst && !this.isEditMode) {
      this.isReturn = true;
      this.form.patchValue({ isReturn: true, returnAgainstId: returnAgainst });
      this.service.get(returnAgainst).subscribe(original => {
        this.form.patchValue({
          companyId: original.companyId,
          customerId: original.customerId,
          warehouseId: original.warehouseId,
          salesOrderId: original.salesOrderId ?? '',
          currencyCode: original.currencyCode || this.companyContext.currentCurrency?.() || 'MYR',
          exchangeRate: original.exchangeRate && original.exchangeRate > 0 ? original.exchangeRate : 1,
        });
        // Add items with negative quantities for return
        original.items?.forEach((item: any) => {
          this.addItemRow({
            ...item,
            quantity: -(Math.abs(item.quantity ?? 0)),
          });
        });
      });
    } else if (!this.isEditMode && qSalesInvoiceId && this.salesInvoiceService) {
      this.salesInvoiceService.get(qSalesInvoiceId).subscribe({
        next: (si) => {
          const itemWarehouse = ((si.items ?? []) as any[]).find(i => i.warehouseId)?.warehouseId ?? (si as any).warehouseId ?? '';
          this.form.patchValue({
            companyId: si.companyId || this.form.get('companyId')?.value,
            customerId: si.customerId || qCustomerId || '',
            warehouseId: itemWarehouse,
            currencyCode: si.currencyCode || this.companyContext.currentCurrency?.() || 'MYR',
            exchangeRate: si.exchangeRate && si.exchangeRate > 0 ? si.exchangeRate : 1,
          });
          if (this.form.get('customerId')?.value) {
            this.onCustomerChanged();
          }
          (si.items ?? []).forEach((item: any) => {
            this.addItemRow({
              itemId: item.itemId,
              description: item.description,
              quantity: Math.abs(item.quantity ?? 0),
              unitPrice: item.unitPrice ?? 0,
              taxAmount: item.taxAmount ?? 0,
              uom: item.uom ?? 'Unit',
              salesOrderItemId: item.salesOrderItemId ?? null,
            });
          });
        },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoad')),
      });
    } else if (!this.isEditMode && qCustomerId) {
      this.form.patchValue({ customerId: qCustomerId });
      this.onCustomerChanged();
    }
  }

  addItemRow(item?: any): void {
    this.items.push(this.fb.group({
      itemId: [item?.itemId ?? '', Validators.required],
      description: [item?.description ?? '', Validators.required],
      quantity: [item?.quantity ?? 1, [Validators.required, ...(this.isReturn ? [] : [Validators.min(0.01)])]],
      unitPrice: [item?.unitPrice ?? 0, [Validators.required, Validators.min(0)]],
      taxAmount: [item?.taxAmount ?? 0],
      uom: [item?.uom ?? 'Unit'],
      salesOrderItemId: [item?.salesOrderItemId ?? null],
    }));
  }

  /** Load active Sales Orders for the selected customer */
  onCustomerChanged(): void {
    const customerId = this.form.get('customerId')?.value;
    if (!customerId) {
      this.availableSOs.set([]);
      return;
    }
    const companyId = this.form.get('companyId')?.value || this.companyContext.currentCompanyId();
    this.soService.getList({
      skipCount: 0, maxResultCount: 100, sorting: '',
      companyId: companyId || undefined,
      status: 'ToDeliverAndBill',
    } as any).subscribe({
      next: res => {
        const orders = (res.items ?? []).filter((so: any) => so.customerId === customerId);
        this.availableSOs.set(orders);
      },
      error: () => this.availableSOs.set([]),
    });
  }

  /** Auto-populate items from selected Sales Order */
  onSalesOrderChanged(): void {
    const soId = this.form.get('salesOrderId')?.value;
    if (!soId) return;

    this.isLoadingSOItems.set(true);
    this.soService.get(soId).subscribe({
      next: (so: SalesOrderDto) => {
        // Clear existing items
        while (this.items.length > 0) this.items.removeAt(0);

        // Auto-fill customer and FX from SO
        if (!this.form.get('customerId')?.value && so.customerId) {
          this.form.patchValue({ customerId: so.customerId });
        }
        if (so.currencyCode) {
          this.form.patchValue({
            currencyCode: so.currencyCode,
            exchangeRate: so.exchangeRate && so.exchangeRate > 0 ? so.exchangeRate : 1,
          });
        }

        // Auto-fill warehouse from first pending item's warehouse (per ERPNext SO→DN mapper)
        let warehouseSet = false;

        // Add only open items with pending delivery qty (commit 33988eeeee: skip closed SO rows)
        let loadedCount = 0;
        (so.items ?? []).forEach((item: any) => {
          if (item.isClosed) return;
          const pendingQty = (item.quantity ?? 0) - (item.deliveredQty ?? 0);
          if (pendingQty > 0) {
            // Auto-set DN-level warehouse from first item's warehouse
            if (!warehouseSet && item.warehouseId && !this.form.get('warehouseId')?.value) {
              this.form.patchValue({ warehouseId: item.warehouseId });
              warehouseSet = true;
            }
            this.addItemRow({
              itemId: item.itemId,
              description: item.description,
              quantity: pendingQty,
              unitPrice: item.unitPrice ?? 0,
              uom: item.uom ?? 'Unit',
              warehouseId: item.warehouseId,
              salesOrderItemId: item.id,
            });
            loadedCount++;
          }
        });

        if (loadedCount > 0) {
          this.toaster.success(this.l.instant('::ItemsLoadedFromSO', loadedCount.toString()));
        } else {
          this.toaster.info(this.l.instant('::AllItemsAlreadyDelivered'));
        }
        this.isLoadingSOItems.set(false);
      },
      error: (err: any) => {
        this.toaster.error(extractAbpErrorMessage(err, this.l.instant('::FailedToLoad')));
        this.isLoadingSOItems.set(false);
      },
    });
  }

  /** Load submitted Pick Lists for Delivery purpose. Per ERPNext: Pick List→DN is primary fulfillment workflow. */
  loadPickLists(): void {
    const companyId = this.form.get('companyId')?.value || this.companyContext.currentCompanyId() || undefined;
    this.pickListService.getList({ companyId, status: 'Submitted', skipCount: 0, maxResultCount: 50, sorting: '' } as any).subscribe({
      next: (res: any) => {
        const lists = (res.items ?? []).filter((pl: any) => pl.purpose === 'Delivery' || pl.purpose === 0);
        this.availablePickLists.set(lists);
      },
      error: () => this.availablePickLists.set([]),
    });
  }

  /** Auto-populate items from a submitted Pick List. Per ERPNext: creates DN with picked items + quantities. */
  getItemsFromPickList(pickListId: string): void {
    if (!pickListId) return;
    this.isLoadingPickListItems.set(true);
    this.pickListService.get(pickListId).subscribe({
      next: (pickList: any) => {
        // Clear existing items
        while (this.items.length > 0) this.items.removeAt(0);

        // Auto-fill customer from pick list if available
        if (pickList.customerId && !this.form.get('customerId')?.value) {
          this.form.patchValue({ customerId: pickList.customerId });
          this.onCustomerChanged();
        }

        // Add only items with pending transfer qty (picked - already transferred)
        let loadedCount = 0;
        (pickList.items ?? []).forEach((item: any) => {
          const pendingQty = (item.pickedQty ?? item.quantity ?? 0) - (item.transferredQty ?? 0);
          if (pendingQty > 0) {
            this.addItemRow({
              itemId: item.itemId,
              description: item.itemName || item.description || '',
              quantity: pendingQty,
              unitPrice: item.rate ?? 0,
              uom: item.uom ?? 'Unit',
            });
            loadedCount++;
          }
        });

        if (loadedCount > 0) {
          this.toaster.success(this.l.instant('::ItemsLoadedFromPickList', loadedCount.toString()));
        } else {
          this.toaster.info(this.l.instant('::AllItemsAlreadyTransferred'));
        }
        this.isLoadingPickListItems.set(false);
      },
      error: (err: any) => {
        this.toaster.error(extractAbpErrorMessage(err, this.l.instant('::FailedToLoad')));
        this.isLoadingPickListItems.set(false);
      },
    });
  }

  removeItem(index: number): void {
    this.items.removeAt(index);
    this.pickedBatches.set({});
  }

  /** Preview FEFO batch allocation for line items via BatchService.autoPickBatchesForDocument. */
  autoPickBatches(): void {
    const warehouseId = this.form.get('warehouseId')?.value;
    const companyId = this.form.get('companyId')?.value || this.companyContext.currentCompanyId();
    if (!warehouseId) {
      this.toaster.warn(this.l.instant('::SelectWarehouse'));
      return;
    }
    const rowIdToIndex: Record<string, number> = {};
    const rows = this.items.controls
      .map((ctrl, idx) => {
        const itemId = ctrl.get('itemId')?.value as string;
        const qty = Number(ctrl.get('quantity')?.value ?? 0);
        if (!itemId || qty <= 0) return null;
        const rowId = `00000000-0000-4000-8000-${String(idx).padStart(12, '0')}`;
        rowIdToIndex[rowId] = idx;
        return { rowId, itemId, warehouseId, requiredStockQty: qty };
      })
      .filter((r): r is NonNullable<typeof r> => r !== null);

    if (rows.length === 0) return;

    this.isAutoPickingBatches.set(true);
    this.batchService.autoPickBatchesForDocument({ companyId: companyId || undefined, rows }).subscribe({
      next: allocations => {
        const mapped: Record<number, AutoPickedBatchAllocationDto> = {};
        for (const alloc of allocations ?? []) {
          const idx = alloc.rowId ? rowIdToIndex[alloc.rowId] : undefined;
          if (idx !== undefined) {
            mapped[idx] = alloc;
          }
        }
        this.pickedBatches.set(mapped);
        this.isAutoPickingBatches.set(false);
      },
      error: (err: any) => {
        this.toaster.error(extractAbpErrorMessage(err, this.l.instant('::FailedToLoad')));
        this.isAutoPickingBatches.set(false);
      },
    });
  }

  save(): void {
    if (this.form.invalid) {
      this.form.markAllAsTouched();
      return;
    }
    const raw = this.form.getRawValue() as any;
    // Convert empty strings to null for nullable Guid fields
    const value = {
      ...raw,
      salesOrderId: raw.salesOrderId || null,
      returnAgainstId: raw.returnAgainstId || null,
      items: (raw.items ?? []).map((item: any) => ({
        ...item,
        salesOrderItemId: item.salesOrderItemId || undefined,
      })),
    };
    if (this.isEditMode) {
      this.service.update(this.entityId!, value).subscribe({
        next: () => { this.form.markAsPristine(); this.router.navigate(['/sales/delivery-notes', this.entityId]); },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
    } else {
      this.service.create(value).subscribe({
        next: () => { this.form.markAsPristine(); this.router.navigate(['/sales/delivery-notes']); },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
    }
  }

  hasUnsavedChanges(): boolean { return this.form.dirty; }

  getItemIds(): string[] {
    return this.items.controls
      .map(c => c.get('itemId')?.value as string)
      .filter(id => !!id);
  }

  /**
   * Resolves the Delivery Note item indicator color by comparing stock_qty (quantity * conversionFactor)
   * against actualQty in stock UOM for draft documents (per ERPNext commit 094131955a).
   */
  getRowAvailabilityIndicatorColor(
    quantity: number,
    conversionFactor: number,
    actualQtyInStockUom: number,
    isRowClosed = false,
    docStatus = 0,
  ): 'green' | 'orange' {
    if (isRowClosed) return 'green';
    if (docStatus === 0) {
      const factor = conversionFactor > 0 ? conversionFactor : 1;
      const stockQty = quantity * factor;
      return stockQty <= actualQtyInStockUom ? 'green' : 'orange';
    }
    return 'green';
  }
}
