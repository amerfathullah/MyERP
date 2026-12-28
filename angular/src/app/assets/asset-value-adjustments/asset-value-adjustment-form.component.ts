import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ReactiveFormsModule, FormBuilder, Validators } from '@angular/forms';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { catchError, of, Subject, switchMap } from 'rxjs';
import { AssetValueAdjustmentService } from '../../proxy/assets/asset-value-adjustment.service';
import { AssetService } from '../../proxy/assets/asset.service';
import { AssetStatus } from '../../proxy/assets/asset-status.enum';
import { AccountService } from '../../proxy/accounting/account.service';
import { CostCenterService } from '../../proxy/accounting/cost-center.service';
import { FinanceBookService } from '../../proxy/accounting/finance-book.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import type { AssetCurrentValueDto, AssetDto } from '../../proxy/assets/models';
import type { AccountDto, CostCenterDto, FinanceBookDto } from '../../proxy/accounting/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';
import { todayLocalDate } from '../../shared/utils/date-defaults.util';
import type { HasUnsavedChanges } from '../../shared/guards/unsaved-changes.guard';

/** Statuses the server refuses to adjust. */
const NOT_ADJUSTABLE = [
  AssetStatus.Draft,
  AssetStatus.Sold,
  AssetStatus.Scrapped,
  AssetStatus.Cancelled,
  AssetStatus.Capitalized,
];

@Component({
  selector: 'app-asset-value-adjustment-form',
  standalone: true,
  imports: [CommonModule, ReactiveFormsModule, RouterLink, PageModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="(isEdit() ? '::EditAssetValueAdjustment' : '::NewAssetValueAdjustment') | abpLocalization">
      <div class="card">
        <div class="card-body">
          <form [formGroup]="form" (ngSubmit)="save()">
            <div class="row g-3">
              <div class="col-md-6">
                <label class="form-label" for="ava-asset">{{ '::Asset' | abpLocalization }} *</label>
                <select id="ava-asset" class="form-select" formControlName="assetId" (change)="onAssetChange()">
                  <option value="">— {{ '::SelectAsset' | abpLocalization }} —</option>
                  @for (a of assets(); track a.id) {
                    <option [value]="a.id">{{ a.assetNumber }} - {{ a.assetName }}</option>
                  }
                </select>
              </div>
              <div class="col-md-6">
                <label class="form-label" for="ava-date">{{ '::Date' | abpLocalization }} *</label>
                <input id="ava-date" type="date" class="form-control" formControlName="date" (change)="refreshCurrentValue()" />
                @if (current()?.lastDepreciationDate; as last) {
                  <small class="form-text text-muted">{{ '::LastDepreciationDate' | abpLocalization }}: {{ last | date:'dd/MM/yyyy' }}</small>
                }
              </div>
              <div class="col-md-4">
                <label class="form-label" for="ava-current">{{ '::CurrentValue' | abpLocalization }}</label>
                <input id="ava-current" type="text" class="form-control text-end" readonly
                  [value]="current() ? (current()!.currentAssetValue | number:'1.2-2') : ''" />
                @if ((current()?.dueDepreciation ?? 0) > 0) {
                  <small class="form-text text-muted">
                    {{ '::DueDepreciationDeducted' | abpLocalization }}: {{ current()!.dueDepreciation | number:'1.2-2' }}
                  </small>
                }
              </div>
              <div class="col-md-4">
                <label class="form-label" for="ava-new">{{ '::NewValue' | abpLocalization }} *</label>
                <input id="ava-new" type="number" class="form-control text-end" formControlName="newAssetValue" step="0.01" min="0" />
              </div>
              <div class="col-md-4">
                <label class="form-label" for="ava-diff">{{ '::Difference' | abpLocalization }}</label>
                <input id="ava-diff" type="text" class="form-control text-end" readonly
                  [value]="difference() | number:'1.2-2'"
                  [class.text-success]="difference() > 0" [class.text-danger]="difference() < 0" />
              </div>
              <div class="col-md-6">
                <label class="form-label" for="ava-account">{{ '::DifferenceAccount' | abpLocalization }} *</label>
                <select id="ava-account" class="form-select" formControlName="differenceAccountId">
                  <option value="">—</option>
                  @for (a of accounts(); track a.id) {
                    <option [value]="a.id">{{ a.accountCode }} - {{ a.accountName }}</option>
                  }
                </select>
                <small class="form-text text-muted">{{ '::DifferenceAccountHint' | abpLocalization }}</small>
              </div>
              <div class="col-md-6">
                <label class="form-label" for="ava-cost-center">{{ '::CostCenter' | abpLocalization }}</label>
                <select id="ava-cost-center" class="form-select" formControlName="costCenterId">
                  <option value="">—</option>
                  @for (c of costCenters(); track c.id) {
                    <option [value]="c.id">{{ c.name }}</option>
                  }
                </select>
              </div>
              @if (financeBooks().length > 0) {
                <div class="col-md-6">
                  <label class="form-label" for="ava-finance-book">{{ '::FinanceBook' | abpLocalization }}</label>
                  <select id="ava-finance-book" class="form-select" formControlName="financeBookId" (change)="refreshCurrentValue()">
                    <option value="">—</option>
                    @for (b of financeBooks(); track b.id) {
                      <option [value]="b.id">{{ b.name }}</option>
                    }
                  </select>
                </div>
              }
              <div class="col-12">
                <label class="form-label" for="ava-notes">{{ '::Notes' | abpLocalization }}</label>
                <textarea id="ava-notes" class="form-control" formControlName="notes" rows="2"></textarea>
              </div>
            </div>
            <hr />
            <div class="d-flex gap-2">
              <button type="submit" class="btn btn-primary" [disabled]="form.invalid || !current() || difference() === 0 || isSaving()">
                @if (isSaving()) { <i class="fa fa-spinner fa-spin me-1"></i> }
                {{ '::Save' | abpLocalization }}
              </button>
              <a class="btn btn-secondary" routerLink="/assets/value-adjustments">{{ '::Cancel' | abpLocalization }}</a>
            </div>
          </form>
        </div>
      </div>
    </abp-page>
  `,
})
export class AssetValueAdjustmentFormComponent implements OnInit, HasUnsavedChanges {
  private service = inject(AssetValueAdjustmentService);
  private assetService = inject(AssetService);
  private accountService = inject(AccountService);
  private costCenterService = inject(CostCenterService);
  private financeBookService = inject(FinanceBookService);
  private companyContext = inject(CompanyContextService);
  private fb = inject(FormBuilder);
  private route = inject(ActivatedRoute);
  private router = inject(Router);
  private toaster = inject(ToasterService);

  private id: string | null = null;
  private valueRequests = new Subject<{ assetId: string; date: string; financeBookId?: string } | null>();

  isEdit = signal(false);
  assets = signal<AssetDto[]>([]);
  accounts = signal<AccountDto[]>([]);
  costCenters = signal<CostCenterDto[]>([]);
  financeBooks = signal<FinanceBookDto[]>([]);
  current = signal<AssetCurrentValueDto | null>(null);
  isSaving = signal(false);

  form = this.fb.group({
    assetId: ['', Validators.required],
    date: [todayLocalDate(), Validators.required],
    // Empty rather than 0: zero is a valid value and writes the whole asset off.
    newAssetValue: [null as number | null, [Validators.required, Validators.min(0)]],
    differenceAccountId: ['', Validators.required],
    costCenterId: [''],
    financeBookId: [''],
    notes: [''],
  });

  constructor() {
    // switchMap drops the answer for a previous asset, date or book that arrives late.
    this.valueRequests
      .pipe(
        switchMap(request =>
          request
            ? this.service.getCurrentValue(request.assetId, request.date, request.financeBookId).pipe(
                catchError(err => {
                  this.showError(err, '::OperationFailed');
                  return of(null);
                })
              )
            : of(null)
        )
      )
      .subscribe(value => this.current.set(value));
  }

  ngOnInit(): void {
    this.id = this.route.snapshot.paramMap.get('id');
    const assetId = this.route.snapshot.queryParamMap.get('assetId');
    if (this.id) {
      this.isEdit.set(true);
      this.loadDraft(this.id);
    } else if (assetId) {
      this.form.patchValue({ assetId });
      this.refreshCurrentValue();
    }

    const companyId = this.companyContext.currentCompanyId() || undefined;
    this.assetService.getList({ companyId, skipCount: 0, maxResultCount: 500 } as any).subscribe({
      next: r => {
        this.assets.set((r.items ?? []).filter(a => !NOT_ADJUSTABLE.includes(a.status!)));
        this.applyAssetCostCenter();
      },
      error: err => this.showError(err, '::LoadFailed'),
    });
    this.accountService.getList({ companyId, skipCount: 0, maxResultCount: 500, sorting: 'accountCode asc' } as any).subscribe({
      next: r => this.accounts.set((r.items ?? []).filter(a => !a.isGroup)),
      error: err => this.showError(err, '::LoadFailed'),
    });
    this.costCenterService.getList({ companyId, skipCount: 0, maxResultCount: 200, sorting: 'name asc' } as any).subscribe({
      next: r => this.costCenters.set((r.items ?? []).filter(c => !c.isGroup)),
      error: err => this.showError(err, '::LoadFailed'),
    });
    this.financeBookService.getList({ companyId, skipCount: 0, maxResultCount: 100 }).subscribe({
      next: r => this.financeBooks.set(r.items ?? []),
      error: err => this.showError(err, '::LoadFailed'),
    });
  }

  private loadDraft(id: string): void {
    this.service.get(id).subscribe({
      next: draft => {
        this.form.patchValue({
          assetId: draft.assetId,
          date: draft.date?.slice(0, 10),
          newAssetValue: draft.newAssetValue,
          differenceAccountId: draft.differenceAccountId,
          costCenterId: draft.costCenterId ?? '',
          financeBookId: draft.financeBookId ?? '',
          notes: draft.notes ?? '',
        });
        this.refreshCurrentValue();
      },
      error: err => this.showError(err, '::LoadFailed'),
    });
  }

  onAssetChange(): void {
    this.form.patchValue({ costCenterId: '' });
    this.applyAssetCostCenter();
    this.refreshCurrentValue();
  }

  /** Per ERPNext PR #71727 the asset's cost center is used unless another one is chosen. */
  private applyAssetCostCenter(): void {
    const asset = this.assets().find(a => a.id === this.form.value.assetId);
    if (!this.isEdit() && asset?.costCenterId && !this.form.value.costCenterId) {
      this.form.patchValue({ costCenterId: asset.costCenterId });
    }
  }

  refreshCurrentValue(): void {
    const { assetId, date, financeBookId } = this.form.getRawValue();
    this.current.set(null);
    this.valueRequests.next(assetId && date ? { assetId, date, financeBookId: financeBookId || undefined } : null);
  }

  difference(): number {
    const value = this.form.value.newAssetValue;
    const current = this.current()?.currentAssetValue;
    if (value == null || current == null) return 0;
    return Math.round((value - current) * 100) / 100;
  }

  hasUnsavedChanges(): boolean {
    return this.form.dirty;
  }

  save(): void {
    if (this.form.invalid || this.isSaving()) return;
    this.isSaving.set(true);
    const val = this.form.getRawValue();
    const input = {
      companyId: this.companyContext.currentCompanyId()!,
      assetId: val.assetId!,
      date: val.date!,
      newAssetValue: val.newAssetValue!,
      differenceAccountId: val.differenceAccountId!,
      costCenterId: val.costCenterId || null,
      financeBookId: val.financeBookId || null,
      notes: val.notes || null,
    };
    const request = this.id ? this.service.update(this.id, input) : this.service.create(input);
    request.subscribe({
      next: () => {
        this.form.markAsPristine();
        this.toaster.success('::SuccessfullySaved');
        this.router.navigate(['/assets/value-adjustments']);
      },
      error: err => {
        this.showError(err, '::SaveFailed');
        this.isSaving.set(false);
      },
    });
  }

  private showError(err: any, fallback: string): void {
    this.toaster.error(extractAbpErrorMessage(err, fallback));
  }
}
