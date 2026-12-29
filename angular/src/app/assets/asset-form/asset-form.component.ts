import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { AbstractControl, ReactiveFormsModule, FormArray, FormBuilder, FormGroup, Validators } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe, LocalizationService } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { AssetStore } from '../store/asset.store';
import { AssetService } from '../../proxy/assets/asset.service';
import { AssetCategoryService } from '../../proxy/assets/asset-category.service';
import { LocationService } from '../../proxy/assets/location.service';
import { CompanyService } from '../../proxy/core/company.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { CostCenterService } from '../../proxy/accounting/cost-center.service';
import { FinanceBookService } from '../../proxy/accounting/finance-book.service';
import { EmployeeService } from '../../proxy/human-resources/employee.service';
import { PurchaseReceiptService } from '../../proxy/purchasing/purchase-receipt.service';
import { PurchaseInvoiceService } from '../../proxy/purchasing/purchase-invoice.service';
import type { CostCenterDto, FinanceBookDto } from '../../proxy/accounting/models';
import type { CompanyDto } from '../../proxy/core/models';
import type {
  AssetCategoryAccountDto,
  AssetCategoryDto,
  AssetFinanceBookDto,
  CreateUpdateAssetFinanceBookDto,
  LocationDto,
} from '../../proxy/assets/models';
import type { EmployeeDto } from '../../proxy/human-resources/models';
import { FormsModule } from '@angular/forms';
import { DepreciationMethod, depreciationMethodOptions } from '../../proxy/assets/depreciation-method.enum';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';
import { formatLocalDate, todayLocalDate } from '../../shared/utils/date-defaults.util';

import { AutoValidationDirective } from '../../shared/directives/auto-validation.directive';
import { ItemPickerComponent } from '../../shared/components/item-picker/item-picker.component';

@Component({
  selector: 'app-asset-form',
  standalone: true,
  imports: [AutoValidationDirective, CommonModule, FormsModule, ReactiveFormsModule, PageModule, LocalizationPipe, ItemPickerComponent],
  templateUrl: './asset-form.component.html',
  changeDetection: ChangeDetectionStrategy.Eager,
  styleUrls: ['./asset-form.component.scss'],
})
export class AssetFormComponent implements OnInit {
  private fb = inject(FormBuilder);
  private route = inject(ActivatedRoute);
  private router = inject(Router);
  private store = inject(AssetStore);
  private assetService = inject(AssetService);
  private assetCategoryService = inject(AssetCategoryService);
  private locationService = inject(LocationService);
  private companyService = inject(CompanyService);
  private companyContext = inject(CompanyContextService);
  private employeeService = inject(EmployeeService);
  private costCenterService = inject(CostCenterService);
  private financeBookService = inject(FinanceBookService);
  private purchaseReceiptService = inject(PurchaseReceiptService);
  private purchaseInvoiceService = inject(PurchaseInvoiceService);
  private toaster = inject(ToasterService);
  private l = inject(LocalizationService);

  form!: FormGroup;
  isEdit = signal<boolean>(false);
  assetId = signal<string | null>(null);
  companies = signal<CompanyDto[]>([]);
  categories = signal<AssetCategoryDto[]>([]);
  locations = signal<LocationDto[]>([]);
  employees = signal<EmployeeDto[]>([]);
  costCenters = signal<CostCenterDto[]>([]);
  financeBooks = signal<FinanceBookDto[]>([]);
  depreciationMethods = depreciationMethodOptions;
  purchaseDocType = signal<'PurchaseReceipt' | 'PurchaseInvoice'>('PurchaseReceipt');
  purchaseDocId = signal<string>('');
  purchaseDocs = signal<Array<{ id: string; number: string }>>([]);
  isFetchingPurchaseDoc = signal(false);
  categoryAccount = signal<AssetCategoryAccountDto | null>(null);
  categoryAccountMissing = signal(false);
  isRateOfDepreciationEntered = signal(false);

  private suggestedStartDate: string | null = null;

  /** The rate drives the schedule of Written Down Value only; the other methods work theirs out. */
  usesDepreciationRate(terms: AbstractControl = this.form): boolean {
    return terms.get('depreciationMethod')?.value === DepreciationMethod.WrittenDownValue;
  }

  /** Finance books besides the first one, whose terms are the asset's own depreciation fields. */
  get extraFinanceBooks(): FormArray<FormGroup> {
    return this.form.get('extraFinanceBooks') as FormArray<FormGroup>;
  }

  /** Books not picked in another row; each book can be used once. */
  selectableFinanceBooks(terms: AbstractControl = this.form): FinanceBookDto[] {
    const taken = [this.form as AbstractControl, ...this.extraFinanceBooks.controls]
      .filter((row) => row !== terms)
      .map((row) => row.get('financeBookId')?.value);
    return this.financeBooks().filter((b) => !taken.includes(b.id));
  }

  canAddFinanceBook(): boolean {
    return this.extraFinanceBooks.enabled && this.extraFinanceBooks.length + 1 < this.financeBooks().length;
  }

  /** A new row starts with the terms of the first book, except its salvage value and rate. */
  addFinanceBook(book?: AssetFinanceBookDto): void {
    const own = this.form.getRawValue();
    this.extraFinanceBooks.push(this.fb.group({
      financeBookId: [book?.financeBookId ?? null, Validators.required],
      depreciationMethod: [book?.depreciationMethod ?? own.depreciationMethod],
      usefulLifeMonths: [book?.usefulLifeMonths ?? own.usefulLifeMonths, [Validators.required, Validators.min(1)]],
      frequencyMonths: [book?.frequencyMonths ?? own.frequencyMonths, [Validators.required, Validators.min(1)]],
      depreciationRate: [book?.depreciationRate ?? 0, [Validators.min(0), Validators.max(100)]],
      depreciationStartDate: [book ? (book.depreciationStartDate?.split('T')[0] ?? null) : own.depreciationStartDate],
      expectedValueAfterUsefulLife: [book?.expectedValueAfterUsefulLife ?? 0, [Validators.min(0)]],
    }));
    this.form.get('financeBookId')?.updateValueAndValidity();
    if (!book) this.form.markAsDirty();
  }

  removeFinanceBook(index: number): void {
    this.extraFinanceBooks.removeAt(index);
    this.form.get('financeBookId')?.updateValueAndValidity();
    this.form.markAsDirty();
  }

  private toFinanceBookTerms(row: any): CreateUpdateAssetFinanceBookDto {
    return {
      financeBookId: row.financeBookId || null,
      depreciationMethod: row.depreciationMethod,
      usefulLifeMonths: row.usefulLifeMonths,
      frequencyMonths: row.frequencyMonths,
      depreciationRate: row.depreciationMethod === DepreciationMethod.WrittenDownValue ? (row.depreciationRate ?? 0) : 0,
      depreciationStartDate: row.depreciationStartDate || null,
      expectedValueAfterUsefulLife: row.expectedValueAfterUsefulLife ?? 0,
    };
  }

  /** Per ERPNext, the posting date defaults to the end of the month the asset comes into use. */
  private suggestDepreciationStartDate(useDate: string | null): void {
    const previous = this.suggestedStartDate;
    const [year, month] = (useDate ?? '').split('-').map(Number);
    this.suggestedStartDate = year > 1900 && month ? formatLocalDate(new Date(year, month, 0)) : null;
    // A date the user picked stays.
    for (const row of [this.form, ...this.extraFinanceBooks.controls]) {
      const control = row.get('depreciationStartDate');
      if (control && (!control.value || control.value === previous)) control.setValue(this.suggestedStartDate);
    }
  }

  private round2(value: number): number {
    return Math.round((value + Number.EPSILON) * 100) / 100;
  }

  private recomputeSalvageFromPercentage(): void {
    const pct = Number(this.form.get('salvageValuePercentage')?.value ?? 0);
    if (pct > 0) {
      const purchaseAmount = Number(this.form.get('purchaseAmount')?.value ?? 0);
      const additionalCost = Number(this.form.get('additionalCost')?.value ?? 0);
      const salvage = this.round2((purchaseAmount + additionalCost) * (pct / 100));
      this.form.patchValue({ expectedValueAfterUsefulLife: salvage }, { emitEvent: false });
    }
  }

  ngOnInit(): void {
    this.form = this.fb.group({
      companyId: ['', Validators.required],
      assetName: ['', [Validators.required, Validators.maxLength(200)]],
      assetCategoryId: [null],
      itemId: [null],
      locationId: [null],
      // Not on screen: kept so that saving an edited draft does not clear them.
      location: [null],
      isCompositeComponent: [false],
      custodianEmployeeId: [null],
      costCenterId: [null],
      purchaseReceiptId: [null],
      purchaseReceiptItemId: [null],
      purchaseInvoiceId: [null],
      purchaseInvoiceItemId: [null],
      purchaseDate: [todayLocalDate(), Validators.required],
      purchaseAmount: [0, [Validators.required, Validators.min(0)]],
      additionalCost: [0, [Validators.min(0)]],
      assetQuantity: [1, [Validators.required, Validators.min(1)]],
      calculateDepreciation: [true],
      // With more than one book, each row needs its own.
      financeBookId: [null, (control: AbstractControl) => (this.form?.get('calculateDepreciation')?.value
        && this.extraFinanceBooks.length > 0 ? Validators.required(control) : null)],
      extraFinanceBooks: this.fb.array([]),
      depreciationMethod: [0],
      usefulLifeMonths: [60, [Validators.min(1)]],
      depreciationRate: [0, [Validators.min(0), Validators.max(100)]],
      frequencyMonths: [12, [Validators.min(1)]],
      availableForUseDate: [null],
      depreciationStartDate: [null],
      openingAccumulatedDepreciation: [0, [Validators.min(0)]],
      openingNumberOfBookedDepreciations: [0, [Validators.min(0)]],
      salvageValuePercentage: [0, [Validators.min(0), Validators.max(100)]],
      expectedValueAfterUsefulLife: [0, [Validators.min(0)]],
      notes: [''],
    });

    // Per ERPNext commit 1211552f18: recompute salvage value from percentage when purchase cost or % changes
    this.form.get('purchaseAmount')?.valueChanges.subscribe(() => this.recomputeSalvageFromPercentage());
    this.form.get('additionalCost')?.valueChanges.subscribe(() => this.recomputeSalvageFromPercentage());
    this.form.get('salvageValuePercentage')?.valueChanges.subscribe(() => this.recomputeSalvageFromPercentage());

    // Per ERPNext commit 8137a8ffdf: preserve expectedValueAfterUsefulLife when user enters depreciation rate
    this.form.get('depreciationRate')?.valueChanges.subscribe((rate) => {
      this.isRateOfDepreciationEntered.set(Number(rate ?? 0) > 0);
    });

    // Hidden rows must not keep the form from being saved.
    this.form.get('calculateDepreciation')?.valueChanges.subscribe((on) => {
      if (on) this.extraFinanceBooks.enable();
      else this.extraFinanceBooks.disable();
      this.form.get('financeBookId')?.updateValueAndValidity();
    });

    this.form.get('availableForUseDate')?.valueChanges.subscribe((date) => this.suggestDepreciationStartDate(date));

    this.companyService.getList({ skipCount: 0, maxResultCount: 100, sorting: '' })
      .subscribe((res) => this.companies.set(res.items ?? []));

    this.assetCategoryService.getList({ skipCount: 0, maxResultCount: 1000, sorting: '' })
      .subscribe((res) => this.categories.set(res.items ?? []));

    this.locationService.getList({ skipCount: 0, maxResultCount: 1000, sorting: '' })
      .subscribe((res) => this.locations.set(res.items ?? []));

    // Auto-fill companyId from context for new documents
    const cid = this.companyContext.currentCompanyId();
    if (cid) this.form.patchValue({ companyId: cid });

    this.loadEmployees(cid || undefined);
    this.loadCostCenters(cid || undefined);
    this.loadFinanceBooks(cid || undefined);

    // Category selection defaults auto-population
    this.form.get('assetCategoryId')?.valueChanges.subscribe((catId) => {
      this.loadCategoryAccount(catId, this.form.get('companyId')?.value);
      if (!catId || this.isEdit()) return;
      const cat = this.categories().find((c) => c.id === catId);
      if (cat) {
        if (cat.nonDepreciableCategory) {
          this.form.patchValue({ calculateDepreciation: false });
        } else if (cat.isDepreciable) {
          const method = cat.defaultDepreciationMethod ?? DepreciationMethod.StraightLine;
          const keepTypedWdvRate = method === DepreciationMethod.WrittenDownValue && this.isRateOfDepreciationEntered();
          this.form.patchValue({
            calculateDepreciation: true,
            depreciationMethod: method,
            usefulLifeMonths: cat.defaultUsefulLifeMonths ?? 60,
            ...(keepTypedWdvRate ? {} : { depreciationRate: cat.defaultDepreciationRate ?? 0 }),
            frequencyMonths: cat.defaultFrequencyMonths ?? 12,
          }, { emitEvent: false });
        }
      }
    });

    this.form.get('companyId')?.valueChanges.subscribe((companyId) => {
      this.loadCategoryAccount(this.form.get('assetCategoryId')?.value, companyId);
      this.loadEmployees(companyId || undefined);
      this.form.patchValue({ costCenterId: null, financeBookId: null });
      this.extraFinanceBooks.clear();
      this.loadCostCenters(companyId || undefined);
      this.loadFinanceBooks(companyId || undefined);
    });

    const id = this.route.snapshot.paramMap.get('id');
    if (id) {
      this.isEdit.set(true);
      this.assetId.set(id);
      this.assetService.get(id).subscribe((asset) => {
        this.form.patchValue({
          companyId: asset.companyId,
          assetName: asset.assetName,
          assetCategoryId: asset.assetCategoryId ?? null,
          itemId: asset.itemId ?? null,
          locationId: asset.locationId ?? null,
          location: asset.locationId ? null : (asset.location ?? null),
          isCompositeComponent: asset.isCompositeComponent ?? false,
          custodianEmployeeId: asset.custodianEmployeeId ?? null,
          costCenterId: asset.costCenterId ?? null,
          purchaseDate: asset.purchaseDate ? asset.purchaseDate.split('T')[0] : '',
          purchaseAmount: asset.purchaseAmount,
          additionalCost: asset.additionalCost,
          calculateDepreciation: asset.calculateDepreciation,
          depreciationMethod: asset.depreciationMethod ?? 0,
          usefulLifeMonths: asset.usefulLifeMonths,
          depreciationRate: asset.depreciationRate,
          frequencyMonths: asset.frequencyMonths ?? 12,
          availableForUseDate: asset.availableForUseDate ? asset.availableForUseDate.split('T')[0] : null,
          depreciationStartDate: asset.depreciationStartDate ? asset.depreciationStartDate.split('T')[0] : null,
          openingAccumulatedDepreciation: asset.openingAccumulatedDepreciation ?? 0,
          openingNumberOfBookedDepreciations: asset.openingNumberOfBookedDepreciations ?? 0,
          expectedValueAfterUsefulLife: asset.expectedValueAfterUsefulLife ?? 0,
          notes: asset.notes ?? '',
        });

        // The first book's terms are the asset's own fields.
        const [firstBook, ...otherBooks] = asset.financeBooks ?? [];
        otherBooks.forEach((book) => this.addFinanceBook(book));
        this.form.patchValue({ financeBookId: firstBook?.financeBookId ?? null });

        // The asset number comes from the company's series, so the company stays.
        this.form.get('companyId')?.disable({ emitEvent: false });

        // Per ERPNext PR #47093 / commit e41720f1a3: allow_on_submit enabled for asset_name field
        // If asset is submitted/depreciating, lock all controls except allow_on_submit fields (assetName, notes)
        if (asset.status !== 0) {
          Object.keys(this.form.controls).forEach((key) => {
            if (key !== 'assetName' && key !== 'notes') {
              this.form.get(key)?.disable();
            }
          });
        }
      });
    } else {
      this.loadPurchaseDocs('PurchaseReceipt');
      const qp = this.route.snapshot.queryParams;
      if (qp?.['purchaseDocType'] && qp?.['purchaseDocId']) {
        this.purchaseDocType.set(qp['purchaseDocType']);
        this.purchaseDocId.set(qp['purchaseDocId']);
        this.fetchFromPurchaseDoc(qp['purchaseDocType'], qp['purchaseDocId'], qp['itemId']);
      }
    }
  }

  private loadEmployees(companyId?: string): void {
    this.employeeService.getList({ companyId: companyId || undefined, skipCount: 0, maxResultCount: 1000, sorting: '' })
      .subscribe((res) => this.employees.set(res.items ?? []));
  }

  private loadCostCenters(companyId?: string): void {
    if (!companyId) {
      this.costCenters.set([]);
      return;
    }
    this.costCenterService.getList({ companyId, skipCount: 0, maxResultCount: 1000, sorting: 'name asc' })
      .subscribe((res) => this.costCenters.set((res.items ?? []).filter((c) => !c.isGroup)));
  }

  private loadFinanceBooks(companyId?: string): void {
    if (!companyId) {
      this.financeBooks.set([]);
      return;
    }
    this.financeBookService.getList({ companyId, skipCount: 0, maxResultCount: 1000, sorting: 'name asc' })
      .subscribe((res) => this.financeBooks.set(res.items ?? []));
  }

  loadCategoryAccount(categoryId: string | null | undefined, companyId: string | null | undefined): void {
    if (!categoryId || !companyId || !this.assetCategoryService.getAccountForCompany) {
      this.categoryAccount.set(null);
      this.categoryAccountMissing.set(false);
      return;
    }
    this.assetCategoryService.getAccountForCompany(categoryId, companyId).subscribe({
      next: (acc) => {
        this.categoryAccount.set(acc ?? null);
        this.categoryAccountMissing.set(!acc?.fixedAssetAccountId);
      },
      error: () => {
        this.categoryAccount.set(null);
        this.categoryAccountMissing.set(true);
      },
    });
  }

  onPurchaseDocTypeChange(docType: 'PurchaseReceipt' | 'PurchaseInvoice'): void {
    this.purchaseDocType.set(docType);
    this.purchaseDocId.set('');
    this.loadPurchaseDocs(docType);
  }

  loadPurchaseDocs(docType: 'PurchaseReceipt' | 'PurchaseInvoice'): void {
    const companyId = this.form?.get('companyId')?.value || this.companyContext.currentCompanyId() || undefined;
    if (docType === 'PurchaseReceipt') {
      this.purchaseReceiptService.getList({ companyId, skipCount: 0, maxResultCount: 100 } as any).subscribe({
        next: res => this.purchaseDocs.set((res.items ?? []).filter(d => !!d.id).map(d => ({ id: d.id!, number: d.receiptNumber ?? d.id! }))),
        error: (err: any) => { this.purchaseDocs.set([]); this.toaster.error(extractAbpErrorMessage(err, this.l.instant('::OperationFailed'))); },
      });
    } else {
      this.purchaseInvoiceService.getList({ companyId, skipCount: 0, maxResultCount: 100 } as any).subscribe({
        next: res => this.purchaseDocs.set((res.items ?? []).filter(d => !!d.id).map(d => ({ id: d.id!, number: d.invoiceNumber ?? d.id! }))),
        error: (err: any) => { this.purchaseDocs.set([]); this.toaster.error(extractAbpErrorMessage(err, this.l.instant('::OperationFailed'))); },
      });
    }
  }

  fetchFromSelectedPurchaseDoc(): void {
    const docId = this.purchaseDocId();
    if (!docId) return;
    const itemId = this.form.get('itemId')?.value || undefined;
    this.fetchFromPurchaseDoc(this.purchaseDocType(), docId, itemId);
  }

  fetchFromPurchaseDoc(docType: string, docId: string, itemId?: string): void {
    if (!docId || this.isFetchingPurchaseDoc()) return;
    this.isFetchingPurchaseDoc.set(true);
    this.assetService.getValuesFromPurchaseDoc(docType, docId, itemId, this.assetId() ?? undefined).subscribe({
      next: vals => {
        this.isFetchingPurchaseDoc.set(false);
        this.form.patchValue({
          companyId: vals.companyId ?? this.form.get('companyId')?.value,
          purchaseDate: vals.purchaseDate ? vals.purchaseDate.split('T')[0] : this.form.get('purchaseDate')?.value,
          availableForUseDate: vals.purchaseDate ? vals.purchaseDate.split('T')[0] : this.form.get('availableForUseDate')?.value,
          purchaseAmount: vals.purchaseAmount ?? 0,
          assetQuantity: vals.assetQuantity ?? 1,
          itemId: vals.itemId ?? this.form.get('itemId')?.value,
          assetName: this.form.get('assetName')?.value || vals.itemName || '',
          locationId: vals.locationId ?? this.form.get('locationId')?.value,
          costCenterId: vals.costCenterId ?? this.form.get('costCenterId')?.value,
          purchaseReceiptId: vals.purchaseReceiptId ?? null,
          purchaseReceiptItemId: vals.purchaseReceiptItemId ?? null,
          purchaseInvoiceId: vals.purchaseInvoiceId ?? null,
          purchaseInvoiceItemId: vals.purchaseInvoiceItemId ?? null,
        });
        this.toaster.success(this.l.instant('::SuccessfullyUpdated'));
      },
      error: (err: any) => {
        this.isFetchingPurchaseDoc.set(false);
        this.toaster.error(extractAbpErrorMessage(err, this.l.instant('::OperationFailed')));
      },
    });
  }

  save(): void {
    if (this.form.invalid) {
      this.form.markAllAsTouched();
      return;
    }
    const { salvageValuePercentage: _salvagePct, financeBookId, extraFinanceBooks, ...rawValue } = this.form.getRawValue();
    void _salvagePct;
    rawValue.financeBooks = rawValue.calculateDepreciation && (financeBookId || extraFinanceBooks.length > 0)
      ? [{ ...rawValue, financeBookId }, ...extraFinanceBooks].map((row) => this.toFinanceBookTerms(row))
      : [];
    rawValue.depreciationRate = this.usesDepreciationRate() ? (rawValue.depreciationRate ?? 0) : 0;
    rawValue.depreciationStartDate = rawValue.depreciationStartDate || null;
    rawValue.availableForUseDate = rawValue.availableForUseDate || null;
    rawValue.openingNumberOfBookedDepreciations = rawValue.openingNumberOfBookedDepreciations ?? 0;
    if (this.isEdit() && this.assetId()) {
      this.assetService.update(this.assetId()!, rawValue as any).subscribe({
        next: () => { this.form.markAsPristine(); this.router.navigate(['/assets', this.assetId()]); },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, this.l.instant('::OperationFailed'))),
      });
    } else {
      this.assetService.create(rawValue as any).subscribe({
        next: () => { this.form.markAsPristine(); this.router.navigate(['/assets']); },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, this.l.instant('::OperationFailed'))),
      });
    }
  }

  cancel(): void {
    if (this.isEdit() && this.assetId()) {
      this.router.navigate(['/assets', this.assetId()]);
    } else {
      this.router.navigate(['/assets']);
    }
  }

  hasUnsavedChanges(): boolean { return this.form.dirty; }
}
