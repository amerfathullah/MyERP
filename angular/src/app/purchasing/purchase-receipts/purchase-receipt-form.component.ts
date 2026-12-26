import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ReactiveFormsModule, FormBuilder, FormArray, Validators } from '@angular/forms';
import { Router, ActivatedRoute } from '@angular/router';
import { LocalizationPipe, LocalizationService } from '@abp/ng.core';
import { PageModule } from '@abp/ng.components/page';
import { ToasterService } from '@abp/ng.theme.shared';
import { PurchaseReceiptService } from '../../proxy/purchasing/purchase-receipt.service';
import { PurchaseOrderService } from '../../proxy/purchasing/purchase-order.service';
import { SupplierService } from '../../proxy/purchasing/supplier.service';
import { WarehouseService } from '../../proxy/inventory/warehouse.service';
import { ItemService } from '../../proxy/inventory/item.service';
import type { CreatePurchaseReceiptDto, PurchaseOrderDto } from '../../proxy/purchasing/models';

import { AutoValidationDirective } from '../../shared/directives/auto-validation.directive';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { todayLocalDate } from '../../shared/utils/date-defaults.util';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-purchase-receipt-form',
  standalone: true,
  imports: [AutoValidationDirective, CommonModule, ReactiveFormsModule, LocalizationPipe, PageModule],
  templateUrl: './purchase-receipt-form.component.html',
  changeDetection: ChangeDetectionStrategy.Eager,
  styleUrls: ['./purchase-receipt-form.component.scss'],
})
export class PurchaseReceiptFormComponent implements OnInit {
  private fb = inject(FormBuilder);
  private router = inject(Router);
  private route = inject(ActivatedRoute);
  private service = inject(PurchaseReceiptService);
  private toaster = inject(ToasterService);
  private supplierService = inject(SupplierService);
  private warehouseService = inject(WarehouseService);
  private itemService = inject(ItemService);
  private companyContext = inject(CompanyContextService);
  private poService = inject(PurchaseOrderService);
  private l = inject(LocalizationService);

  suppliers = signal<any[]>([]);
  warehouses = signal<any[]>([]);
  private allWarehouses: any[] = [];
  availableItems = signal<any[]>([]);
  availablePOs = signal<PurchaseOrderDto[]>([]);
  isLoadingPOItems = signal(false);
  isApplyingPutaway = signal(false);
  isEditMode = false;
  isReturn = false;
  entityId: string | null = null;

  form = this.fb.group({
    companyId: ['', Validators.required],
    supplierId: ['', Validators.required],
    warehouseId: ['', Validators.required],
    postingDate: [todayLocalDate(), Validators.required],
    purchaseOrderId: [''],
    supplierDeliveryNote: [''],
    currencyCode: [this.companyContext.currentCurrency?.() || 'MYR'],
    exchangeRate: [1],
    useTransactionDateExchangeRate: [false],
    isReturn: [false],
    returnAgainstId: [''],
    notes: [''],
    items: this.fb.array([]),
  });

  get items(): FormArray { return this.form.get('items') as FormArray; }

  private setupQtyAutoDerivation(group: any): void {
    const updateReceived = () => {
      if (this.isReturn) return;
      const accepted = Number(group.get('quantity')?.value) || 0;
      const rejected = Number(group.get('rejectedQty')?.value) || 0;
      group.patchValue({ receivedQty: accepted + rejected }, { emitEvent: false });
    };

    group.get('quantity')?.valueChanges.subscribe(() => updateReceived());
    group.get('rejectedQty')?.valueChanges.subscribe(() => updateReceived());
  }

  addItem(): void {
    const itemGroup = this.fb.group({
      itemId: ['', Validators.required],
      description: ['', Validators.required],
      warehouseId: [''],
      receivedQty: [1, [Validators.required]],
      quantity: [1, [Validators.required]],
      rejectedQty: [0],
      rejectedWarehouseId: [''],
      unitPrice: [0, [Validators.required, Validators.min(0)]],
      uom: ['EA'],
      purchaseOrderItemId: [null],
    });
    this.setupQtyAutoDerivation(itemGroup);
    this.items.push(itemGroup);
  }

  removeItem(i: number): void { this.items.removeAt(i); }

  /** Load submitted POs for the selected supplier */
  onSupplierChanged(): void {
    const supplierId = this.form.get('supplierId')?.value;
    if (!supplierId) {
      this.availablePOs.set([]);
      return;
    }
    const companyId = this.form.get('companyId')?.value || this.companyContext.currentCompanyId();
    this.poService.getList({
      skipCount: 0, maxResultCount: 100, sorting: '',
      companyId: companyId || undefined,
      status: 'ToDeliverAndBill',
    } as any).subscribe({
      next: res => {
        // Filter client-side by supplierId (backend may not filter by supplier)
        const pos = (res.items ?? []).filter((po: any) => po.supplierId === supplierId);
        this.availablePOs.set(pos);
      },
      error: (err: any) => { this.availablePOs.set([]); this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')); },
    });
  }

  /** Auto-populate items from selected Purchase Order */
  onPurchaseOrderChanged(): void {
    const poId = this.form.get('purchaseOrderId')?.value;
    if (!poId) return;

    this.isLoadingPOItems.set(true);
    this.poService.get(poId).subscribe({
      next: (po: PurchaseOrderDto) => {
        // Clear existing items
        while (this.items.length > 0) this.items.removeAt(0);

        // Auto-fill supplier and FX from PO
        if (!this.form.get('supplierId')?.value && po.supplierId) {
          this.form.patchValue({ supplierId: po.supplierId });
        }
        if (po.currencyCode) {
          this.form.patchValue({
            currencyCode: po.currencyCode,
            exchangeRate: po.exchangeRate && po.exchangeRate > 0 ? po.exchangeRate : 1,
          });
        }

        // Add only items with pending receipt qty
        let loadedCount = 0;
        (po.items ?? []).forEach(item => {
          const pendingQty = (item.quantity ?? 0) - (item.receivedQty ?? 0);
          if (pendingQty > 0) {
            const itemGroup = this.fb.group({
              itemId: [item.itemId ?? '', Validators.required],
              description: [item.description ?? '', Validators.required],
              warehouseId: [''],
              receivedQty: [pendingQty, [Validators.required]],
              quantity: [pendingQty, [Validators.required]],
              rejectedQty: [0],
              rejectedWarehouseId: [''],
              unitPrice: [item.unitPrice ?? 0, [Validators.required, Validators.min(0)]],
              uom: [item.uom ?? 'EA'],
              purchaseOrderItemId: [item.id ?? null],
            });
            this.setupQtyAutoDerivation(itemGroup);
            this.items.push(itemGroup);
            loadedCount++;
          }
        });

        if (loadedCount > 0) {
          this.toaster.success(this.l.instant('::ItemsLoadedFromPO', loadedCount.toString()));
        } else {
          this.toaster.info(this.l.instant('::AllItemsAlreadyReceived'));
        }
        this.isLoadingPOItems.set(false);
      },
      error: (err: any) => {
        this.toaster.error(extractAbpErrorMessage(err, this.l.instant('::FailedToLoad')));
        this.isLoadingPOItems.set(false);
      },
    });
  }
  /**
   * ERPNext's "Apply Putaway Rule" on Purchase Receipt: asks the backend which warehouses should
   * receive each item given the configured rules' priority and remaining capacity, then rewrites
   * the item rows to match — one row per allocated warehouse.
   *
   * Quantities are summed per item before asking (rules are capacity-limited per item+warehouse,
   * so two rows of the same item must not each be allocated as if the other did not exist), then
   * the returned allocations are walked back across that item's original rows in order, so each
   * row keeps its own price, UOM and PO line while being split at the allocation boundaries.
   */
  applyPutawayRule(): void {
    const companyId = this.form.get('companyId')?.value || this.companyContext.currentCompanyId();
    if (!companyId) { this.toaster.error('::SelectCompanyFirst'); return; }
    if (this.isReturn) { this.toaster.info(this.l.instant('::PutawayNotApplicableToReturns')); return; }

    // Half-finished rows (no item picked yet, or zero qty) are carried through untouched rather
    // than dropped — rebuilding the array must not delete what the user is still typing.
    const rows = (this.items.getRawValue() as any[])
      .map(row => ({ ...row, allocatable: !!row.itemId && Number(row.quantity) > 0 }));
    if (!rows.some(row => row.allocatable)) { this.toaster.info(this.l.instant('::NoItemsAddedYet')); return; }

    const qtyByItem = new Map<string, { qty: number; rejectedQty: number }>();
    rows.filter(row => row.allocatable)
      .forEach(row => {
        const cur = qtyByItem.get(row.itemId) ?? { qty: 0, rejectedQty: 0 };
        cur.qty += Number(row.quantity);
        cur.rejectedQty += Number(row.rejectedQty ?? 0);
        qtyByItem.set(row.itemId, cur);
      });

    this.isApplyingPutaway.set(true);
    this.service.getPutawayAllocations(
      companyId,
      Array.from(qtyByItem, ([itemId, val]) => ({ itemId, qty: val.qty, rejectedQty: val.rejectedQty })),
    ).subscribe({
      next: (allocations: any[]) => {
        this.isApplyingPutaway.set(false);
        this.rebuildItemsFromAllocations(rows, allocations ?? []);
      },
      error: (err: any) => {
        this.isApplyingPutaway.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoad'));
      },
    });
  }

  private rebuildItemsFromAllocations(rows: any[], allocations: any[]): void {
    // An allocation with no warehouse could not be placed by any rule; it stays on the receipt's
    // own warehouse (blank override) so the row is still saveable and visibly unallocated.
    const queueByItem = new Map<string, { warehouseId: string; qty: number }[]>();
    allocations.forEach(a => {
      const queue = queueByItem.get(a.itemId) ?? [];
      queue.push({ warehouseId: a.isUnallocated ? '' : a.warehouseId, qty: Number(a.qty) });
      queueByItem.set(a.itemId, queue);
    });

    if (queueByItem.size === 0) { this.toaster.info(this.l.instant('::NoPutawayRulesYet')); return; }

    const rebuilt: any[] = [];
    let splitCount = 0;
    rows.forEach(row => {
      const queue = row.allocatable ? queueByItem.get(row.itemId) : undefined;
      if (!queue || queue.length === 0) { rebuilt.push(row); return; }

      let pending = Number(row.quantity);
      let producedForRow = 0;
      while (pending > 0 && queue.length > 0) {
        const head = queue[0];
        const take = Math.min(pending, head.qty);
        // ERPNext PR #60426 / commit b174ed38a2: keep rejected_qty on the first split row only
        const rejected = producedForRow === 0 ? Number(row.rejectedQty ?? 0) : 0;
        rebuilt.push({
          ...row,
          quantity: take,
          warehouseId: head.warehouseId,
          rejectedQty: rejected,
          receivedQty: take + rejected,
        });
        producedForRow++;
        pending -= take;
        head.qty -= take;
        if (head.qty <= 0) queue.shift();
      }
      // Anything left over (allocations ran short of the row) keeps the receipt warehouse.
      if (pending > 0) {
        const rejected = producedForRow === 0 ? Number(row.rejectedQty ?? 0) : 0;
        rebuilt.push({
          ...row,
          quantity: pending,
          warehouseId: '',
          rejectedQty: rejected,
          receivedQty: pending + rejected,
        });
        producedForRow++;
      }
      if (producedForRow > 1) splitCount++;
    });

    while (this.items.length > 0) this.items.removeAt(0);
    rebuilt.forEach(row => {
      const itemGroup = this.fb.group({
        itemId: [row.itemId ?? '', Validators.required],
        description: [row.description ?? '', Validators.required],
        warehouseId: [row.warehouseId ?? ''],
        receivedQty: [row.receivedQty ?? row.quantity ?? 1, [Validators.required]],
        quantity: [row.quantity ?? 1, [Validators.required]],
        rejectedQty: [row.rejectedQty ?? 0],
        rejectedWarehouseId: [row.rejectedWarehouseId ?? ''],
        unitPrice: [row.unitPrice ?? 0, [Validators.required, Validators.min(0)]],
        uom: [row.uom ?? 'EA'],
        purchaseOrderItemId: [row.purchaseOrderItemId ?? null],
      });
      this.setupQtyAutoDerivation(itemGroup);
      this.items.push(itemGroup);
    });
    this.form.markAsDirty();

    if (splitCount > 0) {
      this.toaster.success(this.l.instant('::PutawayRuleApplied'));
    } else {
      this.toaster.info(this.l.instant('::PutawayRuleAppliedNoSplit'));
    }
  }

  onItemSelected(index: number, event: Event): void {
    const itemId = (event.target as HTMLSelectElement).value;
    const item = this.availableItems().find((i: any) => i.id === itemId);
    if (item) {
      this.items.at(index).patchValue({ description: item.itemName ?? item.itemCode });
    }
  }

  private applyCompanyWarehouseFilter(): void {
    const companyId = this.form?.get('companyId')?.value || this.companyContext?.currentCompanyId?.() || '';
    if (!companyId) {
      this.warehouses.set(this.allWarehouses);
      return;
    }
    this.warehouses.set(this.allWarehouses.filter((w: any) => !w.companyId || w.companyId === companyId));
  }

  private loadWarehouses(companyId?: string | null): void {
    const cid = companyId || this.form.get('companyId')?.value || this.companyContext.currentCompanyId() || undefined;
    this.warehouseService.getList({ companyId: cid, skipCount: 0, maxResultCount: 200, sorting: '' } as any).subscribe(
      res => {
        this.allWarehouses = (res.items ?? []).filter((w: any) => !w.isGroup);
        this.applyCompanyWarehouseFilter();
      }
    );
  }

  private loadItems(companyId?: string | null): void {
    const cid = companyId || this.form.get('companyId')?.value || this.companyContext.currentCompanyId() || undefined;
    this.itemService.getList({ companyId: cid, skipCount: 0, maxResultCount: 500, sorting: '' }).subscribe(
      res => this.availableItems.set(res.items ?? [])
    );
  }

  ngOnInit(): void {
    this.entityId = this.route.snapshot.paramMap.get('id');
    this.isEditMode = !!this.entityId;

    if (!this.isEditMode) {
      const cid = this.companyContext.currentCompanyId();
      if (cid && !this.form.get('companyId')?.value) this.form.patchValue({ companyId: cid });
    }

    this.supplierService.getList({ skipCount: 0, maxResultCount: 200, sorting: '' }).subscribe(
      res => this.suppliers.set(res.items ?? [])
    );
    this.loadWarehouses(this.form.get('companyId')?.value);
    this.loadItems(this.form.get('companyId')?.value);
    this.form.get('companyId')?.valueChanges.subscribe((companyId) => {
      this.loadWarehouses(companyId);
      this.loadItems(companyId);
    });

    if (this.isEditMode) {
      this.service.get(this.entityId!).subscribe(pr => {
        this.form.patchValue({
          companyId: pr.companyId,
          supplierId: pr.supplierId,
          warehouseId: pr.warehouseId ?? '',
          postingDate: pr.postingDate,
          purchaseOrderId: pr.purchaseOrderId ?? '',
          supplierDeliveryNote: pr.supplierDeliveryNote ?? '',
          currencyCode: pr.currencyCode || this.companyContext.currentCurrency?.() || 'MYR',
          exchangeRate: pr.exchangeRate && pr.exchangeRate > 0 ? pr.exchangeRate : 1,
          useTransactionDateExchangeRate: pr.useTransactionDateExchangeRate ?? false,
          notes: (pr as any).notes ?? '',
        });
        (pr.items ?? []).forEach((item: any) => {
          const itemGroup = this.fb.group({
            itemId: [item.itemId ?? '', Validators.required],
            description: [item.description ?? '', Validators.required],
            warehouseId: [item.warehouseId ?? ''],
            receivedQty: [item.receivedQty ?? item.quantity ?? 1, [Validators.required]],
            quantity: [item.quantity ?? 1, [Validators.required]],
            rejectedQty: [item.rejectedQty ?? 0],
            rejectedWarehouseId: [item.rejectedWarehouseId ?? ''],
            unitPrice: [item.unitPrice ?? 0, [Validators.required, Validators.min(0)]],
            uom: [item.uom ?? 'EA'],
            purchaseOrderItemId: [item.purchaseOrderItemId ?? null],
          });
          this.setupQtyAutoDerivation(itemGroup);
          this.items.push(itemGroup);
        });
      });
    }

    // Handle return creation from detail page "Create Return" / "Return Rejected Qty" action
    const qp = this.route.snapshot?.queryParams ?? {};
    const returnAgainst = qp['returnAgainst'];
    const returnRejectedOnly = qp['returnRejected'] === 'true';
    const qSupplierId = this.route.snapshot?.queryParamMap?.get('supplierId') ?? qp['supplierId'];
    const qPurchaseOrderId = this.route.snapshot?.queryParamMap?.get('purchaseOrderId') ?? qp['purchaseOrderId'];
    if (returnAgainst && !this.isEditMode) {
      this.isReturn = true;
      this.form.patchValue({ isReturn: true, returnAgainstId: returnAgainst });
      this.service.get(returnAgainst).subscribe(original => {
        this.form.patchValue({
          companyId: original.companyId,
          supplierId: original.supplierId,
          warehouseId: original.warehouseId ?? '',
          purchaseOrderId: original.purchaseOrderId ?? '',
          currencyCode: original.currencyCode || this.companyContext.currentCurrency?.() || 'MYR',
          exchangeRate: original.exchangeRate && original.exchangeRate > 0 ? original.exchangeRate : 1,
          useTransactionDateExchangeRate: original.useTransactionDateExchangeRate ?? false,
        });
        const mappedItems = this.mapOriginalReceiptItemsForReturn(original.items ?? [], returnRejectedOnly);
        mappedItems.forEach((mapped: any) => {
          const itemGroup = this.fb.group({
            itemId: [mapped.itemId ?? '', Validators.required],
            description: [mapped.description ?? '', Validators.required],
            warehouseId: [mapped.warehouseId ?? ''],
            receivedQty: [mapped.receivedQty, [Validators.required]],
            quantity: [mapped.quantity, [Validators.required]],
            rejectedQty: [mapped.rejectedQty],
            rejectedWarehouseId: [mapped.rejectedWarehouseId ?? ''],
            returnQtyFromRejectedWarehouse: [mapped.returnQtyFromRejectedWarehouse ?? false],
            unitPrice: [mapped.unitPrice ?? 0, [Validators.required, Validators.min(0)]],
            uom: [mapped.uom ?? 'EA'],
            purchaseOrderItemId: [mapped.purchaseOrderItemId ?? null],
          });
          this.items.push(itemGroup);
        });
      });
    } else if (!this.isEditMode) {
      if (qSupplierId) {
        this.form.patchValue({ supplierId: qSupplierId });
        this.onSupplierChanged();
      }
      if (qPurchaseOrderId) {
        this.form.patchValue({ purchaseOrderId: qPurchaseOrderId });
        this.onPurchaseOrderChanged();
      }
    }
  }

  /**
   * Maps original Purchase Receipt items into negative return rows, supporting
   * ReturnQtyFromRejectedWarehouse mode where rejected stock is returned from the rejected warehouse
   * (ERPNext commits 4cc2ffb2a8, b11c0c4076, 67725d7fd6, 097411fb47, 3837f7b46a).
   */
  mapOriginalReceiptItemsForReturn(items: any[], returnFromRejectedWarehouse = false): any[] {
    if (returnFromRejectedWarehouse) {
      return (items ?? [])
        .filter((item: any) => Number(item.rejectedQty ?? 0) > 0)
        .map((item: any) => {
          const rejQty = -Math.abs(Number(item.rejectedQty ?? 0));
          return {
            itemId: item.itemId ?? '',
            description: item.description ?? '',
            warehouseId: item.rejectedWarehouseId ?? item.warehouseId ?? '',
            receivedQty: rejQty,
            quantity: rejQty,
            rejectedQty: 0,
            rejectedWarehouseId: item.rejectedWarehouseId ?? '',
            returnQtyFromRejectedWarehouse: true,
            unitPrice: item.unitPrice ?? 0,
            uom: item.uom ?? 'EA',
            purchaseOrderItemId: item.purchaseOrderItemId ?? null,
          };
        });
    }

    return (items ?? []).map((item: any) => {
      const itemQty = Number(item.quantity ?? 0);
      const itemRejected = Number(item.rejectedQty ?? 0);
      const returnQty = itemQty > 0 ? -Math.abs(itemQty) : 0;
      const returnRejected = itemRejected > 0 ? -Math.abs(itemRejected) : 0;
      return {
        itemId: item.itemId ?? '',
        description: item.description ?? '',
        warehouseId: item.warehouseId ?? '',
        receivedQty: returnQty + returnRejected,
        quantity: returnQty,
        rejectedQty: returnRejected,
        rejectedWarehouseId: item.rejectedWarehouseId ?? '',
        returnQtyFromRejectedWarehouse: false,
        unitPrice: item.unitPrice ?? 0,
        uom: item.uom ?? 'EA',
        purchaseOrderItemId: item.purchaseOrderItemId ?? null,
      };
    });
  }

  save(): void {
    if (this.form.invalid) {
      this.form.markAllAsTouched();
      return;
    }
    const raw = this.form.getRawValue() as any;
    // Convert empty strings to null for nullable Guid fields
    const dto = {
      ...raw,
      purchaseOrderId: raw.purchaseOrderId || null,
      returnAgainstId: raw.returnAgainstId || null,
      items: (raw.items ?? []).map((item: any) => ({
        ...item,
        purchaseOrderItemId: item.purchaseOrderItemId || undefined,
        warehouseId: item.warehouseId || null,
        rejectedWarehouseId: item.rejectedWarehouseId || null,
        receivedQty: Number(item.receivedQty) || (Number(item.quantity) + (Number(item.rejectedQty) || 0)),
        rejectedQty: Number(item.rejectedQty) || 0,
      })),
    } as unknown as CreatePurchaseReceiptDto;
    if (this.isEditMode) {
      this.service.update(this.entityId!, dto).subscribe({
        next: () => {
          this.form.markAsPristine();
          this.toaster.success('::SuccessfullyUpdated');
          this.router.navigate(['/purchasing/receipts', this.entityId]);
        },
        error: (err) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToUpdate')),
      });
    } else {
      this.service.create(dto).subscribe({
        next: () => {
          this.form.markAsPristine();
          this.toaster.success('::SuccessfullyCreated');
          this.router.navigate(['/purchasing/receipts']);
        },
        error: (err) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToCreate')),
      });
    }
  }

  cancel(): void {
    this.router.navigate(['/purchasing/receipts']);
  }

  hasUnsavedChanges(): boolean { return this.form.dirty; }
}
