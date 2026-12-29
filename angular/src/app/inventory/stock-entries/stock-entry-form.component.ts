import { Component, inject, OnInit, signal, computed, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ReactiveFormsModule, FormsModule, FormBuilder, FormArray, Validators } from '@angular/forms';
import { Router, ActivatedRoute } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { StockEntryService } from '../../proxy/inventory/stock-entry.service';
import { StockEntryType } from '../../proxy/inventory/stock-entry-type.enum';
import { ItemService } from '../../proxy/inventory/item.service';
import { WarehouseService } from '../../proxy/inventory/warehouse.service';
import { CompanyService } from '../../proxy/core/company.service';
import { ManufacturingService } from '../../proxy/controllers/manufacturing.service';
import { StockBalanceService } from '../../proxy/inventory/stock-balance.service';
import { UomService } from '../../proxy/inventory/uom.service';

import { AutoValidationDirective } from '../../shared/directives/auto-validation.directive';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { SaveShortcutDirective } from '../../shared/directives/save-shortcut.directive';
import { BarcodeScannerComponent, ScanEvent } from '../../shared/components/barcode-scanner/barcode-scanner.component';
import { ItemPickerComponent } from '../../shared/components/item-picker/item-picker.component';
import type { CreateStockEntryDto, CreateStockEntryItemDto, ItemDto, StockEntryDto, StockEntryItemDto } from '../../proxy/inventory/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';
import { todayLocalDate } from '../../shared/utils/date-defaults.util';
import { putawaySplitsForRow } from '../../shared/utils/putaway.util';
import { shortId } from '../../shared/utils/short-id.util';

// Map display labels → numeric enum values for API
const ENTRY_TYPE_TO_ENUM: Record<string, number> = {
  'MaterialReceipt': StockEntryType.MaterialReceipt,
  'MaterialIssue': StockEntryType.MaterialIssue,
  'MaterialTransfer': StockEntryType.MaterialTransfer,
  'MaterialTransferForManufacture': StockEntryType.MaterialTransferForManufacture,
  'Manufacture': StockEntryType.Manufacture,
  'Repack': StockEntryType.Repack,
  'SendToSubcontractor': StockEntryType.SendToSubcontractor,
  'MaterialConsumptionForManufacture': StockEntryType.MaterialConsumptionForManufacture,
  'Disassemble': StockEntryType.Disassemble,
  'SendToWarehouse': StockEntryType.SendToWarehouse,
  'ReceiveAtWarehouse': StockEntryType.ReceiveAtWarehouse,
  'SubcontractingDelivery': StockEntryType.SubcontractingDelivery,
  'SubcontractingReturn': StockEntryType.SubcontractingReturn,
  'Adjustment': StockEntryType.Adjustment,
};

// Reverse map: numeric enum → display label for edit mode
const ENUM_TO_ENTRY_TYPE: Record<number, string> = Object.entries(ENTRY_TYPE_TO_ENUM)
  .reduce((acc, [k, v]) => ({ ...acc, [v]: k }), {} as Record<number, string>);

interface StockEntryRow {
  itemId: string | undefined;
  itemName: string | undefined;
  qty: number;
  uom: string;
  stockUom: string;
  conversionFactor: number;
  transferQty: number;
  basicRate: number;
  fetchedBasicRate: number;
  amount: number;
  setBasicRateManually: boolean;
  isFinishedItem: boolean;
  sourceWarehouseId: string;
  targetWarehouseId: string;
  materialRequestItemId: string | null;
  saved: StockEntryItemDto | null;
}

@Component({
  selector: 'app-stock-entry-form',
  standalone: true,
  imports: [
    AutoValidationDirective, SaveShortcutDirective, BarcodeScannerComponent, ItemPickerComponent, CommonModule, ReactiveFormsModule, FormsModule, PageModule, LocalizationPipe],
  templateUrl: './stock-entry-form.component.html',
  changeDetection: ChangeDetectionStrategy.Eager,
  styleUrls: ['./stock-entry-form.component.scss'],
})
export class StockEntryFormComponent implements OnInit {
  private fb = inject(FormBuilder);
  private router = inject(Router);
  private route = inject(ActivatedRoute);
  private service = inject(StockEntryService);
  private warehouseService = inject(WarehouseService);
  private companyService = inject(CompanyService);
  private toaster = inject(ToasterService);
  private companyContext = inject(CompanyContextService);
  private mfgService = inject(ManufacturingService);
  private stockBalanceService = inject(StockBalanceService);
  private itemService = inject(ItemService, { optional: true });
  private uomService = inject(UomService, { optional: true });

  uoms = signal<string[]>([]);
  isApplyingPutaway = signal(false);
  /** Entry being edited: fields the form does not show go back to the API unchanged. */
  private loadedEntry: StockEntryDto | null = null;

  warehouses = signal<any[]>([]);
  private allWarehouses: any[] = [];
  companies = signal<any[]>([]);
  workOrders = signal<any[]>([]);
  boms = signal<any[]>([]);
  selectedBomId = signal<string>('');
  linkedWorkOrderId: string | null = null;
  isLoadingBOM = false;
  isEditMode = false;
  entityId: string | null = null;
  showBomPicker = false;
  selectedWorkOrderId = '';
  selectedCompanyId = signal<string>('');

  // Per ERPNext PR #60189 (commit 5b1bade8a2): exclude current company's sample retention warehouse from source warehouse pickers
  sourceWarehouses = computed(() => {
    const cid = this.selectedCompanyId();
    const all = this.warehouses();
    if (!cid) return all;

    const company = this.companies().find(c => c.id === cid);
    if (company?.sampleRetentionWarehouseId) {
      return all.filter(w => w.id !== company.sampleRetentionWarehouseId);
    }
    return all;
  });

  // Stock availability per item (fetched on item selection)
  // Map: itemId → { actualQty, reservedQty, availableQty, projectedQty, warehouseName }
  itemStockInfo = signal<Record<string, { actualQty: number; reservedQty: number; availableQty: number; projectedQty: number }>>({});

  produceQty = signal<number>(1);

  form = this.fb.group({
    companyId: ['', Validators.required],
    entryType: ['MaterialReceipt', Validators.required],
    postingDate: [todayLocalDate(), Validators.required],
    sourceWarehouse: [''],
    targetWarehouse: [''],
    notes: [''],
    items: this.fb.array([]),
  });
  get items(): FormArray {
    return this.form.get('items') as FormArray;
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
    const cid = companyId || this.form?.get('companyId')?.value || this.companyContext?.currentCompanyId?.() || undefined;
    this.warehouseService.getList({ companyId: cid, skipCount: 0, maxResultCount: 200, sorting: '' } as any).subscribe(
      res => {
        this.allWarehouses = (res.items ?? []).filter((w: any) => !w.isGroup);
        this.applyCompanyWarehouseFilter();
      });
  }

  private loadManufacturingRefs(companyId?: string | null): void {
    const cid = companyId || this.form?.get('companyId')?.value || this.companyContext?.currentCompanyId?.() || undefined;
    this.mfgService.getWorkOrderList({ companyId: cid, maxResultCount: 100, skipCount: 0, sorting: '' } as any).subscribe({
      next: (res: any) => this.workOrders.set(res.items ?? []),
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
    this.mfgService.getBomList({ companyId: cid, maxResultCount: 100, skipCount: 0, sorting: '' } as any).subscribe({
      next: (res: any) => this.boms.set(res.items ?? []),
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  ngOnInit(): void {
    this.entityId = this.route.snapshot.paramMap.get('id');
    this.isEditMode = !!this.entityId;

    if (!this.isEditMode) {
      const cid = this.companyContext.currentCompanyId();
      if (cid && !this.form.get('companyId')?.value) this.form.patchValue({ companyId: cid });
    }

    this.selectedCompanyId.set(this.form.get('companyId')?.value ?? '');
    this.form.get('companyId')?.valueChanges.subscribe(cid => {
      this.selectedCompanyId.set(cid ?? '');
      this.loadWarehouses(cid);
      this.loadManufacturingRefs(cid);
    });

    // Load warehouses, companies, and manufacturing references for dropdown selectors
    const initialCompanyId = this.form.get('companyId')?.value;
    this.loadWarehouses(initialCompanyId);
    this.companyService.getList({ skipCount: 0, maxResultCount: 100, sorting: '' }).subscribe(
      res => this.companies.set(res.items ?? []));
    this.loadManufacturingRefs(initialCompanyId);
    this.uomService?.getList({ isEnabled: true, skipCount: 0, maxResultCount: 1000, sorting: '' }).subscribe({
      next: res => this.uoms.set((res.items ?? []).map(u => u.uomName ?? '').filter(name => !!name)),
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });

    if (this.isEditMode) {
      this.service.get(this.entityId!).subscribe({
        next: se => this.loadEntry(se),
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoad')),
      });
      return; // Skip query-param processing for edit mode
    }

    const params = this.route.snapshot.queryParams;
    if (params['purpose']) {
      const purposeMap: Record<string, string> = {
        'MaterialTransferForManufacture': 'MaterialTransferForManufacture',
        'Manufacture': 'Manufacture',
        'MaterialIssue': 'MaterialIssue',
        'MaterialTransfer': 'MaterialTransfer',
        'MaterialReceipt': 'MaterialReceipt',
      };
      this.form.patchValue({ entryType: purposeMap[params['purpose']] ?? params['purpose'] });
    }
    if (params['workOrderId']) {
      this.linkedWorkOrderId = params['workOrderId'];
      this.form.patchValue({ notes: `Against Work Order: ${shortId(params['workOrderId'])}...` });
      this.loadBomItems(params['workOrderId']);
    }
    if (params['materialRequestId']) {
      this.loadMaterialRequestItems(params['materialRequestId']);
    }
    if (params['sourceWarehouse']) {
      this.form.patchValue({ sourceWarehouse: params['sourceWarehouse'] });
    }
    if (params['targetWarehouse']) {
      this.form.patchValue({ targetWarehouse: params['targetWarehouse'] });
    }
    if (!params['workOrderId'] && !params['materialRequestId'] && (params['itemCode'] || params['itemId']) && this.itemService) {
      const companyId = this.form.get('companyId')?.value || undefined;
      if (params['itemId']) {
        this.itemService.get(params['itemId']).subscribe({
          next: (item) => {
            if (!item) return;
            if (this.items.length === 0) this.addItem();
            this.items.at(0).patchValue({ itemId: item.id, itemName: item.itemName || item.itemCode || '', uom: item.uom || '' });
            this.onItemSelected(0, item);
          },
          error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
        });
      } else if (params['itemCode']) {
        this.itemService.getList({ companyId, filter: params['itemCode'], maxResultCount: 20, skipCount: 0, sorting: '' } as any).subscribe({
          next: (res) => {
            const matched = (res.items ?? []).find((i: any) => i.itemCode === params['itemCode']) ?? (res.items ?? [])[0];
            if (!matched) return;
            if (this.items.length === 0) this.addItem();
            this.items.at(0).patchValue({ itemId: matched.id, itemName: matched.itemName || matched.itemCode || '', uom: matched.uom || '' });
            this.onItemSelected(0, matched);
          },
          error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
        });
      }
    }
  }

  isStandaloneManufactureOrConsumption(): boolean {
    const type = this.form.get('entryType')?.value;
    return !this.linkedWorkOrderId && (type === 'Manufacture' || type === 'MaterialConsumptionForManufacture');
  }

  onProduceQtyChanged(qty: number): void {
    this.produceQty.set(qty > 0 ? qty : 1);
    if (this.linkedWorkOrderId) {
      this.loadBomItems(this.linkedWorkOrderId);
    } else if (this.selectedBomId()) {
      this.loadStandaloneBomItems(this.selectedBomId());
    }
  }

  loadStandaloneBomItems(bomId: string): void {
    if (!bomId) return;
    this.isLoadingBOM = true;
    const qty = this.produceQty();
    const isConsumptionOnly = this.form.get('entryType')?.value === 'MaterialConsumptionForManufacture';
    this.service.getManufactureItems(bomId, qty).subscribe({
      next: (result) => {
        this.isLoadingBOM = false;
        if (result.sourceWarehouseId) {
          this.form.patchValue({ sourceWarehouse: result.sourceWarehouseId });
        }
        if (!isConsumptionOnly && result.fgWarehouseId) {
          this.form.patchValue({ targetWarehouse: result.fgWarehouseId });
        }
        const rows = isConsumptionOnly
          ? (result.items ?? []).filter((i: any) => i.isRawMaterial)
          : (result.items ?? []);
        this.items.clear();
        for (const item of rows) {
          const itemQty = item.requiredQty ?? 0;
          const rate = item.rate ?? 0;
          this.items.push(this.createRow({
            itemId: item.itemId,
            itemName: item.isRawMaterial ? (item.itemName ?? '') : `✓ ${item.itemName ?? ''}`,
            qty: itemQty,
            uom: item.stockUom ?? '',
            stockUom: item.stockUom ?? '',
            basicRate: rate,
            isFinishedItem: !item.isRawMaterial,
            sourceWarehouseId: item.sourceWarehouseId ?? '',
            targetWarehouseId: isConsumptionOnly ? '' : (item.targetWarehouseId ?? ''),
          }));
        }
        this.toaster.info('::LoadedItemsFromBom', undefined, { messageLocalizationParams: [String(rows.length)] });
      },
      error: (err: any) => {
        this.isLoadingBOM = false;
        this.toaster.warn(extractAbpErrorMessage(err, '::CouldNotLoadBomItems'));
      },
    });
  }

  loadBomItems(workOrderId: string): void {
    this.isLoadingBOM = true;
    const qty = this.produceQty();
    this.service.getManufactureItems(workOrderId, qty).subscribe({
      next: (result) => {
        this.isLoadingBOM = false;
        if (result.sourceWarehouseId) {
          this.form.patchValue({ sourceWarehouse: result.sourceWarehouseId });
        }
        if (result.fgWarehouseId) {
          this.form.patchValue({ targetWarehouse: result.fgWarehouseId });
        }
        // Clear and populate items from BOM (RM + FG)
        this.items.clear();
        for (const item of result.items ?? []) {
          this.items.push(this.createRow({
            itemId: item.itemId,
            itemName: item.isRawMaterial ? (item.itemName ?? '') : `✓ ${item.itemName ?? ''}`,
            qty: item.requiredQty ?? 0,
            uom: item.stockUom ?? '',
            stockUom: item.stockUom ?? '',
            basicRate: item.rate ?? 0,
            isFinishedItem: !item.isRawMaterial,
            sourceWarehouseId: item.sourceWarehouseId ?? '',
            targetWarehouseId: item.targetWarehouseId ?? '',
          }));
        }
        const rmCount = (result.items ?? []).filter((i: any) => i.isRawMaterial).length;
        const fgCount = (result.items ?? []).filter((i: any) => !i.isRawMaterial).length;
        this.toaster.info('::LoadedBomRmAndFg', undefined, { messageLocalizationParams: [String(rmCount), String(fgCount)] });
      },
      error: (err: any) => {
        this.isLoadingBOM = false;
        this.toaster.warn(extractAbpErrorMessage(err, '::CouldNotLoadBomItems'));
      },
    });
  }

  getItemsFromBom(): void {
    if (!this.selectedWorkOrderId) return;
    this.linkedWorkOrderId = this.selectedWorkOrderId;
    this.showBomPicker = false;
    this.loadBomItems(this.selectedWorkOrderId);
  }

  loadMaterialRequestItems(materialRequestId: string): void {
    this.service.getItemsFromMaterialRequest(materialRequestId).subscribe({
      next: (result: any) => {
        if (result.suggestedPurpose) {
          this.form.patchValue({ entryType: result.suggestedPurpose });
        }
        if (result.sourceWarehouseId) {
          this.form.patchValue({ sourceWarehouse: result.sourceWarehouseId });
        }
        if (result.targetWarehouseId) {
          this.form.patchValue({ targetWarehouse: result.targetWarehouseId });
        }
        this.form.patchValue({ notes: `Against Material Request: ${result.materialRequestNumber ?? shortId(materialRequestId)}` });

        // Populate items
        while (this.items.length > 0) this.items.removeAt(0);
        for (const item of result.items ?? []) {
          const qty = item.quantity ?? 0;
          const rate = item.basicRate ?? 0;
          this.items.push(this.createRow({
            itemId: item.itemId,
            itemName: item.itemName ?? '',
            qty,
            uom: item.uom ?? '',
            conversionFactor: item.conversionFactor ?? 1,
            basicRate: rate,
            sourceWarehouseId: result.sourceWarehouseId ?? '',
            targetWarehouseId: item.warehouseId ?? result.targetWarehouseId ?? '',
            materialRequestItemId: item.materialRequestItemId ?? null,
          }));
        }
        this.toaster.success('::ItemsLoadedFromMaterialRequest', undefined, { messageLocalizationParams: [String(result.items?.length ?? 0)] });
      },
      error: (err: any) => {
        this.toaster.warn(extractAbpErrorMessage(err, '::CouldNotLoadMaterialRequestItems'));
      },
    });
  }

  /** Returns true when entry type consumes stock from source warehouse (needs availability check) */
  isStockOutType(): boolean {
    const type = this.form.get('entryType')?.value;
    return ['MaterialIssue', 'MaterialTransfer', 'MaterialTransferForManufacture',
      'SendToSubcontractor', 'MaterialConsumptionForManufacture', 'SendToWarehouse',
      'SubcontractingDelivery'].includes(type);
  }

  /**
   * Per ERPNext: Source Warehouse is shown for types that consume/move stock.
   * Hidden for: MaterialReceipt, ReceiveAtWarehouse, Adjustment
   */
  showSourceWarehouse(): boolean {
    const type = this.form.get('entryType')?.value;
    return !['MaterialReceipt', 'ReceiveAtWarehouse', 'Adjustment'].includes(type);
  }

  /**
   * Per ERPNext: Target Warehouse is shown for types that receive stock.
   * Hidden for: MaterialIssue, MaterialConsumptionForManufacture
   */
  showTargetWarehouse(): boolean {
    const type = this.form.get('entryType')?.value;
    return !['MaterialIssue', 'MaterialConsumptionForManufacture'].includes(type);
  }

  /** Returns available qty for item at given row index (from source warehouse), or null if not loaded */
  getItemAvailableQty(index: number): number | null {
    const itemId = this.items.at(index)?.get('itemId')?.value;
    if (!itemId) return null;
    const info = this.itemStockInfo();
    return info[itemId]?.availableQty ?? null;
  }

  /** Every item row, wherever it comes from, has the same controls. */
  private createRow(row: Partial<StockEntryRow>) {
    const qty = row.qty ?? 1;
    const conversionFactor = Number(row.conversionFactor) > 0 ? Number(row.conversionFactor) : 1;
    const basicRate = row.basicRate ?? 0;
    const transferQty = qty * conversionFactor;
    return this.fb.group({
      itemId: [row.itemId ?? '', Validators.required],
      itemName: [row.itemName ?? '', Validators.required],
      qty: [qty, [Validators.required, Validators.min(0.0001)]],
      uom: [row.uom ?? ''],
      stockUom: [row.stockUom ?? ''],
      conversionFactor: [conversionFactor],
      transferQty: [transferQty],
      basicRate: [basicRate],
      fetchedBasicRate: [row.fetchedBasicRate ?? basicRate],
      amount: [Math.round(transferQty * basicRate * 100) / 100],
      setBasicRateManually: [row.setBasicRateManually ?? false],
      isFinishedItem: [row.isFinishedItem ?? false],
      sourceWarehouseId: [row.sourceWarehouseId ?? ''],
      targetWarehouseId: [row.targetWarehouseId ?? ''],
      materialRequestItemId: [row.materialRequestItemId ?? null],
      // Saved row this one came from, for fields the grid does not show.
      saved: [row.saved ?? null],
    });
  }

  private loadEntry(se: StockEntryDto): void {
    this.loadedEntry = se;
    this.linkedWorkOrderId = se.workOrderId ?? null;
    if (Number(se.fgCompletedQty) > 0) this.produceQty.set(Number(se.fgCompletedQty));

    const rows = se.items ?? [];
    const sharedWarehouse = (ids: (string | null | undefined)[]) =>
      ids.length > 0 && ids.every(id => id && id === ids[0]) ? ids[0]! : '';
    this.form.patchValue({
      companyId: se.companyId ?? '',
      entryType: ENUM_TO_ENTRY_TYPE[se.entryType ?? 0] ?? 'MaterialReceipt',
      postingDate: (se.postingDate ?? '').substring(0, 10) || todayLocalDate(),
      notes: se.notes ?? '',
      sourceWarehouse: sharedWarehouse(rows.map(r => r.sourceWarehouseId)),
      targetWarehouse: sharedWarehouse(rows.map(r => r.targetWarehouseId)),
    });

    this.items.clear();
    rows.forEach(item => this.items.push(this.createRow({
      itemId: item.itemId,
      itemName: item.itemName || item.itemId,
      qty: item.quantity ?? 1,
      // Older rows may hold a factor without a UOM name; naming the stock UOM would reset it to 1.
      uom: item.uom || ((item.conversionFactor ?? 1) === 1 ? item.stockUom : '') || '',
      stockUom: item.stockUom ?? '',
      conversionFactor: item.conversionFactor ?? 1,
      basicRate: this.rateWithoutAdditionalCost(se, item),
      // A saved rate counts as typed: opening the entry must not replace it.
      fetchedBasicRate: 0,
      setBasicRateManually: item.setBasicRateManually ?? false,
      isFinishedItem: item.isFinishedItem ?? false,
      sourceWarehouseId: item.sourceWarehouseId ?? '',
      targetWarehouseId: item.targetWarehouseId ?? '',
      materialRequestItemId: item.materialRequestItemId ?? null,
      saved: item,
    })));
    this.form.markAsPristine();
  }

  /** The API adds each row's share of the additional costs to its rate on save; sent back as is, it would be added twice. */
  private rateWithoutAdditionalCost(se: StockEntryDto, item: StockEntryItemDto): number {
    const rate = Number(item.valuationRate ?? 0);
    const stockQty = Number(item.stockQty ?? 0);
    if (!(Number(se.totalAdditionalCosts) > 0) || stockQty <= 0) return rate;
    return Math.max(0, Math.round((rate - Number(item.additionalCost ?? 0) / stockQty) * 1e6) / 1e6);
  }

  isProductionType(): boolean {
    return ['Manufacture', 'Repack', 'Disassemble'].includes(this.form.get('entryType')?.value ?? '');
  }

  /** Only these purposes let the user mark which rows are produced. */
  showFinishedItem(): boolean {
    return ['Manufacture', 'Repack'].includes(this.form.get('entryType')?.value ?? '');
  }

  uomOptions(index: number): string[] {
    const row = this.items.at(index);
    const own = [row?.get('stockUom')?.value, row?.get('uom')?.value].filter((u: string) => !!u);
    return Array.from(new Set([...own, ...this.uoms()]));
  }

  /** Asks the server for the factor to the stock UOM. A UOM without one goes back to the stock UOM. */
  onUomChanged(index: number): void {
    const row = this.items.at(index);
    const itemId = row?.get('itemId')?.value;
    const uom = row?.get('uom')?.value;
    if (!row || !itemId || !uom) return;

    const apply = (conversionFactor: number) => {
      row.patchValue({ conversionFactor });
      this.onRowQtyOrConversionChanged(this.items.controls.indexOf(row));
    };
    if (uom === row.get('stockUom')?.value) { apply(1); return; }

    const isStale = () => row.get('itemId')?.value !== itemId || row.get('uom')?.value !== uom
      || !this.items.controls.includes(row);
    this.service.getUomConversionFactor(itemId, uom).subscribe({
      next: factor => { if (!isStale()) apply(Number(factor) || 1); },
      error: (err: any) => {
        if (isStale()) return;
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
        row.patchValue({ uom: row.get('stockUom')?.value ?? '' });
        apply(1);
      },
    });
  }

  /** ERPNext offers apply_putaway_rule on these two purposes only. */
  canApplyPutaway(): boolean {
    return ['MaterialReceipt', 'MaterialTransfer'].includes(this.form.get('entryType')?.value ?? '');
  }

  applyPutawayRule(): void {
    const raw = this.form.getRawValue() as any;
    if (!raw.companyId) { this.toaster.error('::SelectCompanyFirst'); return; }

    // Rows still being typed stay as they are.
    const rows = raw.items as StockEntryRow[];
    const sent = rows.map((_, index) => index).filter(index => rows[index].itemId && Number(rows[index].qty) > 0);
    if (sent.length === 0) { this.toaster.info('::NoItemsAddedYet'); return; }

    const isTransfer = raw.entryType === 'MaterialTransfer';
    this.isApplyingPutaway.set(true);
    this.service.suggestPutawayAllocations(raw.companyId, ENTRY_TYPE_TO_ENUM[raw.entryType] as StockEntryType, sent.map(index => ({
      itemId: rows[index].itemId,
      qty: Number(rows[index].qty),
      rejectedQty: 0,
      uom: rows[index].uom || undefined,
      conversionFactor: Number(rows[index].conversionFactor) || 1,
      sourceWarehouseId: isTransfer ? (rows[index].sourceWarehouseId || raw.sourceWarehouse || null) : null,
    }))).subscribe({
      next: allocations => {
        this.isApplyingPutaway.set(false);
        const result: StockEntryRow[] = [];
        let placed = false, split = false, noSpace = false;
        rows.forEach((row, index) => {
          const parts = putawaySplitsForRow(allocations, sent.indexOf(index));
          if (parts.length === 0) { result.push(row); return; }
          placed = true;
          split ||= parts.length > 1;
          noSpace ||= parts.some(part => !part.warehouseId);
          parts.forEach(part => result.push({ ...row, qty: part.qty, targetWarehouseId: part.warehouseId }));
        });
        if (!placed) { this.toaster.info('::NoPutawayRulesYet'); return; }

        // A header target would silently fill the rows no rule could place.
        this.form.patchValue({ targetWarehouse: '' });
        this.items.clear();
        result.forEach(row => this.items.push(this.createRow(row)));
        this.form.markAsDirty();
        if (noSpace) this.toaster.warn('::PutawayNoFreeSpace');
        else if (split) this.toaster.success('::PutawayRuleApplied');
        else this.toaster.info('::PutawayRuleAppliedNoSplit');
      },
      error: (err: any) => {
        this.isApplyingPutaway.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoad'));
      },
    });
  }

  addItem(): void {
    const warehouses = this.applyDefaultWarehousesPreservingExistingRow(
      '',
      '',
      this.form.get('sourceWarehouse')?.value,
      this.form.get('targetWarehouse')?.value,
      '',
    );
    this.items.push(this.createRow({
      sourceWarehouseId: warehouses.sourceWarehouseId ?? '',
      targetWarehouseId: warehouses.targetWarehouseId ?? '',
    }));
  }

  removeItem(index: number): void {
    this.items.removeAt(index);
  }

  onItemSelected(index: number, item: ItemDto | null): void {
    const row = this.items.at(index);
    if (!row) return;

    // Per ERPNext PR #67385 & PR #72493: clear previous item's basicRate, fetchedBasicRate, and manual override flag when item changes
    row.patchValue({
      basicRate: 0,
      fetchedBasicRate: 0,
      setBasicRateManually: false,
    }, { emitEvent: false });

    if (item?.id) {
      const basicRate = item.standardBuyingPrice ?? 0;
      const uom = item.uom ?? '';
      row.patchValue({
        itemName: item.itemName ?? item.itemCode,
        uom,
        stockUom: uom,
        conversionFactor: 1,
        basicRate,
        fetchedBasicRate: basicRate,
      });
      this.calculateRowAmount(index);
      this.fetchStockAndRateForItem(index, item.id);
    } else {
      this.calculateRowAmount(index);
    }
  }

  /**
   * Per ERPNext PR #72493 (commit 3af2734c89): returns true when a row's basicRate is empty/zero
   * or still equals the last rate fetched by the form (so warehouse changes refresh it, while
   * user-typed rates — including rates cleared and retyped — stay preserved).
   */
  isFetchedBasicRate(basicRate: number, fetchedBasicRate: number): boolean {
    const rate = Number(basicRate) || 0;
    const fetched = Number(fetchedBasicRate) || 0;
    return !rate || rate === fetched;
  }

  /**
   * Per ERPNext PR #72493: refreshes stock & fetched basic rates for all rows with an item selected
   * when the document-level source or target warehouse changes.
   */
  onHeaderWarehouseChanged(changed?: 'source' | 'target'): void {
    this.items.controls.forEach((ctrl, idx) => {
      // Per ERPNext set_warehouse_in_children: the header warehouse goes to every row. Production
      // entries keep theirs, as materials and finished goods use different warehouses.
      if (changed && !this.isProductionType()) {
        const headerWarehouse = this.form.get(changed === 'source' ? 'sourceWarehouse' : 'targetWarehouse')?.value ?? '';
        ctrl.patchValue(changed === 'source'
          ? { sourceWarehouseId: headerWarehouse }
          : { targetWarehouseId: headerWarehouse }, { emitEvent: false });
      }
      const itemId = ctrl.get('itemId')?.value;
      if (itemId) {
        this.fetchStockAndRateForItem(idx, itemId);
      }
    });
  }

  /**
   * Per ERPNext PR #67385 (commit f96bb188cb): on Material Receipt, preserve a user-typed positive basicRate
   * when UOM/qty/batch changes instead of overwriting it from stock valuation lookup.
   */
  shouldPreserveBasicRateOnRowChange(
    entryType: string | null | undefined,
    basicRate: number,
    setBasicRateManually: boolean,
  ): boolean {
    const hasReceiptRate = entryType === 'MaterialReceipt' && Number(basicRate) > 0;
    return setBasicRateManually || hasReceiptRate;
  }

  /**
   * Per ERPNext PR #60751 & PR #67385:
   * Recalculates stock entry row amounts and transfer_qty when qty or conversion factor changes.
   * Preserves manual rate or positive Material Receipt rate; otherwise refetches basic rate if source warehouse set.
   */
  onRowQtyOrConversionChanged(index: number): void {
    const row = this.items.at(index);
    if (!row) return;

    const qty = Number(row.get('qty')?.value ?? 0);
    const conv = Number(row.get('conversionFactor')?.value ?? 1) || 1;
    const transferQty = qty * conv;
    row.patchValue({ transferQty }, { emitEvent: false });

    const sourceWarehouse = row.get('sourceWarehouseId')?.value || this.form.get('sourceWarehouse')?.value;
    const itemId = row.get('itemId')?.value;
    const setBasicRateManually = !!row.get('setBasicRateManually')?.value;
    const basicRate = Number(row.get('basicRate')?.value ?? 0);
    const entryType = this.form.get('entryType')?.value;

    if (this.shouldPreserveBasicRateOnRowChange(entryType, basicRate, setBasicRateManually)) {
      this.calculateRowAmount(index);
      return;
    }

    if (sourceWarehouse && itemId) {
      this.fetchStockAndRateForItem(index, itemId);
    } else {
      this.calculateRowAmount(index);
    }
  }

  onRateChanged(index: number): void {
    const row = this.items.at(index);
    if (!row) return;
    const rate = Number(row.get('basicRate')?.value ?? 0);
    const fetched = Number(row.get('fetchedBasicRate')?.value ?? 0);
    // Per ERPNext PR #72493: a rate the user types stays typed, even if cleared or later set back to the fetched rate
    const nextFetched = rate !== fetched ? 0 : fetched;
    const entryType = this.form.get('entryType')?.value;
    const isManual = entryType === 'MaterialReceipt'
      ? !this.isFetchedBasicRate(rate, nextFetched)
      : true;
    row.patchValue({
      fetchedBasicRate: nextFetched,
      setBasicRateManually: isManual,
    }, { emitEvent: false });
    this.calculateRowAmount(index);
  }

  calculateRowAmount(index: number): void {
    const row = this.items.at(index);
    if (!row) return;
    const qty = Number(row.get('qty')?.value ?? 0);
    const conv = Number(row.get('conversionFactor')?.value ?? 1) || 1;
    const rate = Number(row.get('basicRate')?.value ?? 0);
    const transferQty = qty * conv;
    const amount = transferQty * rate;
    row.patchValue({ transferQty, amount: Math.round(amount * 100) / 100 }, { emitEvent: false });
  }

  totalAmount(): number {
    return this.items.controls.reduce((sum, ctrl) => sum + (Number(ctrl.get('amount')?.value) || 0), 0);
  }

  /**
   * Resolves warehouse availability indicator color for a Stock Entry row by comparing rounded transferQty
   * against actual warehouse stock (per ERPNext commits 98d21bd399 and 7dfeb67e39).
   */
  getRowWarehouseIndicatorColor(
    sourceWarehouseId: string | null | undefined,
    transferQty: number,
    actualWarehouseQty: number,
    precision = 4,
  ): 'blue' | 'green' | 'orange' {
    if (!sourceWarehouseId) return 'blue';
    const factor = Math.pow(10, precision);
    const roundedTransferQty = Math.round((transferQty + Number.EPSILON) * factor) / factor;
    return roundedTransferQty <= actualWarehouseQty ? 'green' : 'orange';
  }

  /**
   * Applies document-level default warehouses to a new row while preserving a duplicated row's own warehouses.
   * Per ERPNext PR #68786 (commit 925aacca46, fixing PR #67369): tells a duplicated row apart by its
   * item_name rather than stock_uom (defaults can pre-fill stock_uom on a new row, never item_name).
   * When rowItemName is omitted, falls back to the empty-warehouse check for backwards compatibility.
   */
  applyDefaultWarehousesPreservingExistingRow(
    rowSourceWarehouseId: string | null | undefined,
    rowTargetWarehouseId: string | null | undefined,
    defaultSourceWarehouseId: string | null | undefined,
    defaultTargetWarehouseId: string | null | undefined,
    rowItemName?: string | null,
  ): { sourceWarehouseId: string | null; targetWarehouseId: string | null } {
    const isNewRow = rowItemName !== undefined
      ? !rowItemName
      : (!rowSourceWarehouseId && !rowTargetWarehouseId);
    if (isNewRow) {
      return {
        sourceWarehouseId: defaultSourceWarehouseId || rowSourceWarehouseId || null,
        targetWarehouseId: defaultTargetWarehouseId || rowTargetWarehouseId || null,
      };
    }
    return {
      sourceWarehouseId: rowSourceWarehouseId || null,
      targetWarehouseId: rowTargetWarehouseId || null,
    };
  }

  /**
   * Recalculates total additional costs on row change, duplicate, or delete-all
   * (per ERPNext commits e52b960933 and 6d27618a69).
   */
  recalculateTotalAdditionalCosts(costBaseAmounts: number[] | null | undefined): number {
    if (!costBaseAmounts || costBaseAmounts.length === 0) return 0;
    const sum = costBaseAmounts.reduce((acc, v) => acc + (Number(v) || 0), 0);
    return Math.round((sum + Number.EPSILON) * 10000) / 10000;
  }

  /**
   * Fetches stock availability and valuation rate for an item across warehouses.
   * Per ERPNext PR #60751 & PR #72493:
   * - Ignores stale async responses when the row's item or active warehouse changed in-flight.
   * - On Material Receipt, refreshes a fetched basicRate on warehouse change while keeping a
   *   user-typed basicRate untouched.
   */
  fetchStockAndRateForItem(index: number, itemId: string): void {
    if (!itemId) return;
    const row = this.items.at(index);
    const resolveActiveWarehouse = (targetRow: any): string =>
      targetRow?.get('sourceWarehouseId')?.value
      || targetRow?.get('targetWarehouseId')?.value
      || this.form.get('sourceWarehouse')?.value
      || this.form.get('targetWarehouse')?.value
      || '';

    const requestedWarehouse = resolveActiveWarehouse(row);
    this.stockBalanceService.getItemStock(itemId).subscribe({
      next: (result: any) => {
        const currentRow = this.items.at(index);
        if (
          !currentRow
          || currentRow.get('itemId')?.value !== itemId
          || resolveActiveWarehouse(currentRow) !== requestedWarehouse
        ) {
          return;
        }

        if (result?.length > 0) {
          const matchingBin = requestedWarehouse
            ? result.find((b: any) => b.warehouseId === requestedWarehouse) || result[0]
            : result[0];
          const info = this.itemStockInfo();
          this.itemStockInfo.set({
            ...info,
            [itemId]: {
              actualQty: matchingBin.actualQty ?? 0,
              reservedQty: matchingBin.reservedQty ?? 0,
              availableQty: (matchingBin.actualQty ?? 0) - (matchingBin.reservedQty ?? 0),
              projectedQty: matchingBin.projectedQty ?? 0,
            }
          });

          const entryType = this.form.get('entryType')?.value;
          const currentRate = Number(currentRow.get('basicRate')?.value ?? 0);
          const fetchedRate = Number(currentRow.get('fetchedBasicRate')?.value ?? 0);
          const shouldRefreshRate = entryType === 'MaterialReceipt'
            ? this.isFetchedBasicRate(currentRate, fetchedRate)
            : !currentRow.get('setBasicRateManually')?.value;

          if (shouldRefreshRate) {
            const rate = matchingBin.valuationRate ?? 0;
            currentRow.patchValue({ basicRate: rate, fetchedBasicRate: rate }, { emitEvent: false });
            this.calculateRowAmount(index);
          }
        }
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  /**
   * Handle barcode scan results per ERPNext patterns:
   * - Warehouse scan: sets warehouse context (sticky, all subsequent items use it)
   * - Serial item: always creates new row
   * - Non-serial item: increments qty if same item exists, otherwise new row
   */
  onBarcodeScan(event: ScanEvent): void {
    const { result, warehouseContext } = event;

    if (!result.success) return;

    // Warehouse context scan — update source/target warehouse
    if (result.scanType === 4 && result.warehouseId) {
      // Set the source warehouse (for issue/transfer) on form if present
      if (this.form.get('sourceWarehouse')) {
        this.form.patchValue({ sourceWarehouse: result.warehouseId });
      }
      this.toaster.info('::LocationSetTo', undefined, { messageLocalizationParams: [result.warehouseName ?? ''] });
      return;
    }

    // Item/Serial/Batch scan — add or increment
    if (!result.itemId) return;

    // Per gotcha #127: serial items always get new rows
    if (result.action === 2 /* AddNewRow */ || result.hasSerialNo) {
      this.addScannedItem(result);
      return;
    }

    // Per gotcha #127: non-serial items increment qty on existing row
    const existingIndex = this.items.controls.findIndex(
      ctrl => ctrl.get('itemId')?.value === result.itemId
    );

    if (existingIndex >= 0) {
      const currentQty = this.items.at(existingIndex).get('qty')?.value ?? 0;
      this.items.at(existingIndex).patchValue({ qty: currentQty + 1 });
      this.onRowQtyOrConversionChanged(existingIndex);
    } else {
      this.addScannedItem(result);
    }
  }

  /** Barcode results carry the UOM the code was printed for; the server knows its factor. */
  private addScannedItem(result: ScanEvent['result']): void {
    this.items.push(this.createRow({
      itemId: result.itemId,
      itemName: result.itemName ?? result.itemCode ?? '',
      uom: result.uom ?? '',
      sourceWarehouseId: this.form.get('sourceWarehouse')?.value ?? '',
      targetWarehouseId: this.form.get('targetWarehouse')?.value ?? '',
    }));
    const index = this.items.length - 1;
    if (result.uom) this.onUomChanged(index);
    else this.fetchStockAndRateForItem(index, result.itemId!);
  }

  save(): void {
    if (this.form.invalid) return;
    const raw = this.form.getRawValue() as any;
    // Convert entryType from display string to numeric enum
    const entryType = ENTRY_TYPE_TO_ENUM[raw.entryType] ?? 0;
    const loaded = this.loadedEntry;
    const dto: CreateStockEntryDto = {
      ...this.unshownHeaderFields(loaded),
      companyId: raw.companyId,
      entryType,
      postingDate: raw.postingDate,
      notes: raw.notes || undefined,
      workOrderId: this.linkedWorkOrderId || undefined,
      fgCompletedQty: loaded ? this.editedFgCompletedQty(loaded) : (this.produceQty() > 0 ? this.produceQty() : undefined),
      items: (raw.items ?? []).map((item: StockEntryRow) => this.toItemDto(item, raw)),
    };
    if (this.isEditMode) {
      this.service.update(this.entityId!, dto).subscribe({
        next: () => { this.form.markAsPristine(); this.toaster.success('::SuccessfullyUpdated'); this.router.navigate(['/inventory/stock-entries', this.entityId]); },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::UpdateFailed')),
      });
    } else {
      this.service.create(dto).subscribe({
        next: () => { this.form.markAsPristine(); this.toaster.success('::SuccessfullyCreated'); this.router.navigate(['/inventory/stock-entries']); },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::CreateFailed')),
      });
    }
  }

  private toItemDto(item: StockEntryRow, header: any): CreateStockEntryItemDto {
    // In production entries materials only leave a warehouse and finished goods only enter one.
    const usesSource = this.showSourceWarehouse() && !(this.showFinishedItem() && item.isFinishedItem);
    const usesTarget = this.showTargetWarehouse() && !(this.showFinishedItem() && !item.isFinishedItem && !item.saved?.secondaryItemType);
    const saved = item.saved?.itemId === item.itemId ? item.saved : null;
    return {
      itemId: item.itemId,
      quantity: Number(item.qty) || 0,
      uom: item.uom || undefined,
      conversionFactor: Number(item.conversionFactor) || 1,
      valuationRate: item.basicRate ? Number(item.basicRate) : undefined,
      setBasicRateManually: !!item.setBasicRateManually,
      sourceWarehouseId: (usesSource && (item.sourceWarehouseId || header.sourceWarehouse)) || null,
      targetWarehouseId: (usesTarget && (item.targetWarehouseId || header.targetWarehouse)) || null,
      isFinishedItem: item.isFinishedItem ?? false,
      materialRequestItemId: item.materialRequestItemId || null,
      batchId: saved?.batchId,
      allowZeroValuationRate: saved?.allowZeroValuationRate ?? false,
      secondaryItemType: saved?.secondaryItemType,
      valuationType: saved?.valuationType,
      bomSecondaryItemId: saved?.bomSecondaryItemId,
      costCenterId: saved?.costCenterId,
      expenseAccountId: saved?.expenseAccountId,
      projectId: saved?.projectId,
      // With document-level costs the API works the row shares out again.
      additionalCost: Number(this.loadedEntry?.totalAdditionalCosts) > 0 ? 0 : (saved?.additionalCost ?? 0),
    };
  }

  private unshownHeaderFields(se: StockEntryDto | null): Partial<CreateStockEntryDto> {
    if (!se) return {};
    return {
      referenceType: se.referenceType,
      referenceId: se.referenceId,
      jobCardId: se.jobCardId,
      processLossQty: se.processLossQty,
      processLossPercentage: se.processLossPercentage,
      isFgConversion: se.isFgConversion,
      weightPerPiece: se.weightPerPiece,
      totalAdditionalCosts: se.totalAdditionalCosts,
      costCenterId: se.costCenterId,
      projectId: se.projectId,
      isOpening: se.isOpening,
      isReturn: se.isReturn,
    };
  }

  /** The quantity is only on screen for production entries; others keep what was saved. */
  private editedFgCompletedQty(se: StockEntryDto): number | undefined {
    return this.linkedWorkOrderId || this.isStandaloneManufactureOrConsumption() ? this.produceQty() : se.fgCompletedQty;
  }

  cancel(): void {
    this.router.navigate(['/inventory/stock-entries']);
  }
  hasUnsavedChanges(): boolean { return this.form.dirty; }
}
