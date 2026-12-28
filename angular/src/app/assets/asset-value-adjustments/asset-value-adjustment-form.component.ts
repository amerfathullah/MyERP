import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ReactiveFormsModule, FormBuilder, Validators } from '@angular/forms';
import { Router, RouterLink } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { AssetValueAdjustmentService } from '../../proxy/assets/asset-value-adjustment.service';
import { AssetService } from '../../proxy/assets/asset.service';
import { AccountService } from '../../proxy/accounting/account.service';
import { FinanceBookService } from '../../proxy/accounting/finance-book.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import type { AssetDto } from '../../proxy/assets/models';
import type { AccountDto, FinanceBookDto } from '../../proxy/accounting/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';
import { todayLocalDate } from '../../shared/utils/date-defaults.util';

@Component({
  selector: 'app-asset-value-adjustment-form',
  standalone: true,
  imports: [CommonModule, ReactiveFormsModule, RouterLink, PageModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::NewAssetValueAdjustment' | abpLocalization">
      <div class="card">
        <div class="card-body">
          <form [formGroup]="form" (ngSubmit)="save()">
            <div class="row g-3">
              <div class="col-md-6">
                <label class="form-label">{{ '::Asset' | abpLocalization }} *</label>
                <select class="form-select" formControlName="assetId" (change)="onAssetChange()">
                  <option value="">— Select Asset —</option>
                  @for (a of assets(); track a.id) {
                    <option [value]="a.id">{{ a.assetName }}</option>
                  }
                </select>
              </div>
              <div class="col-md-3">
                <label class="form-label">{{ '::Date' | abpLocalization }} *</label>
                <input type="date" class="form-control" formControlName="date" (change)="onDateChange()" />
              </div>
              <div class="col-md-3">
                <label class="form-label">{{ '::CurrentValue' | abpLocalization }}</label>
                <input type="number" class="form-control" formControlName="currentAssetValue" [readonly]="true" />
              </div>
              <div class="col-md-3">
                <label class="form-label">{{ '::NewValue' | abpLocalization }} *</label>
                <input type="number" class="form-control" formControlName="newAssetValue" step="0.01" (input)="calcDiff()" />
              </div>
              <div class="col-md-3">
                <label class="form-label">{{ '::Difference' | abpLocalization }}</label>
                <input type="number" class="form-control" [value]="difference()" [readonly]="true"
                  [class.text-success]="difference() > 0" [class.text-danger]="difference() < 0" />
              </div>
              <div class="col-md-6">
                <label class="form-label">{{ '::DifferenceAccount' | abpLocalization }} *</label>
                <select class="form-select" formControlName="differenceAccountId">
                  <option value="">{{ '::SelectAccount' | abpLocalization }}</option>
                  @for (acc of accounts(); track acc.id) {
                    <option [value]="acc.id">{{ acc.accountCode ? acc.accountCode + ' — ' : '' }}{{ acc.accountName }}</option>
                  }
                </select>
              </div>
              @if (financeBooks().length > 0) {
                <div class="col-md-3">
                  <label class="form-label">{{ '::FinanceBook' | abpLocalization }}</label>
                  <select class="form-select" formControlName="financeBookId">
                    <option [ngValue]="null">—</option>
                    @for (fb of financeBooks(); track fb.id) {
                      <option [ngValue]="fb.id">{{ fb.name }}</option>
                    }
                  </select>
                </div>
              }
              @if (inheritedCostCenterName()) {
                <div class="col-md-3">
                  <label class="form-label">{{ '::CostCenter' | abpLocalization }}</label>
                  <input type="text" class="form-control" [value]="inheritedCostCenterName()" [readonly]="true" />
                </div>
              }
              <div class="col-md-6">
                <label class="form-label">{{ '::Notes' | abpLocalization }}</label>
                <textarea class="form-control" formControlName="notes" rows="2"></textarea>
              </div>
            </div>
            <hr />
            <div class="d-flex gap-2">
              <button type="submit" class="btn btn-primary" [disabled]="form.invalid || isSaving()">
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
export class AssetValueAdjustmentFormComponent implements OnInit {
  private service = inject(AssetValueAdjustmentService);
  private assetService = inject(AssetService);
  private accountService = inject(AccountService, { optional: true });
  private financeBookService = inject(FinanceBookService, { optional: true });
  private companyContext = inject(CompanyContextService);
  private fb = inject(FormBuilder);
  private router = inject(Router);
  private toaster = inject(ToasterService);

  assets = signal<AssetDto[]>([]);
  accounts = signal<AccountDto[]>([]);
  financeBooks = signal<FinanceBookDto[]>([]);
  difference = signal(0);
  inheritedCostCenterName = signal('');
  isSaving = signal(false);

  form = this.fb.group({
    assetId: ['', Validators.required],
    date: [todayLocalDate(), Validators.required],
    currentAssetValue: [0],
    newAssetValue: [0, [Validators.required, Validators.min(0)]],
    differenceAccountId: ['', Validators.required],
    financeBookId: [null as string | null],
    costCenterId: [''],
    notes: [''],
  });

  ngOnInit(): void {
    const companyId = this.companyContext.currentCompanyId() || undefined;
    this.assetService.getList({ companyId, skipCount: 0, maxResultCount: 200 } as any).subscribe(r => {
      this.assets.set(r.items ?? []);
    });
    this.accountService?.getList({ companyId, isGroup: false, skipCount: 0, maxResultCount: 500 }).subscribe(r => {
      this.accounts.set((r.items ?? []).filter(a => !a.isGroup));
    });
    this.financeBookService?.getList({ companyId, skipCount: 0, maxResultCount: 100 }).subscribe(r => {
      this.financeBooks.set(r.items ?? []);
    });
  }

  onAssetChange(): void {
    const assetId = this.form.get('assetId')?.value;
    const asset = this.assets().find(a => a.id === assetId);
    if (asset) {
      // Per ERPNext PR #71727: inherit Cost Center from selected Asset when not explicitly overridden
      if (!this.form.get('costCenterId')?.value && asset.costCenterId) {
        this.form.get('costCenterId')?.setValue(asset.costCenterId);
      }
      this.inheritedCostCenterName.set(asset.costCenterName || '');
      this.refreshCurrentAssetValue(asset);
    } else {
      this.inheritedCostCenterName.set('');
    }
  }

  onDateChange(): void {
    const assetId = this.form.get('assetId')?.value;
    const asset = this.assets().find(a => a.id === assetId);
    if (asset) {
      this.refreshCurrentAssetValue(asset);
    }
  }

  private refreshCurrentAssetValue(asset: AssetDto): void {
    const baseValue = asset.valueAfterDepreciation ?? asset.purchaseAmount ?? 0;
    const adjDate = (this.form.get('date')?.value || '').slice(0, 10);
    // Per ERPNext PR #71724: deduct unposted due depreciation rows on or before adjustment date
    const dueDepreciation = (asset.schedule ?? [])
      .filter(row => !row.isBooked && adjDate && (row.scheduleDate || '').slice(0, 10) <= adjDate)
      .reduce((sum, row) => sum + (row.depreciationAmount ?? 0), 0);
    const effectiveCurrent = Math.max(0, Math.round((baseValue - dueDepreciation) * 100) / 100);
    this.form.get('currentAssetValue')?.setValue(effectiveCurrent);
    this.calcDiff();
  }

  calcDiff(): void {
    const cur = this.form.get('currentAssetValue')?.value ?? 0;
    const nw = this.form.get('newAssetValue')?.value ?? 0;
    this.difference.set(Number(nw) - Number(cur));
  }

  save(): void {
    if (this.form.invalid) return;
    this.isSaving.set(true);
    const val = this.form.getRawValue();
    const cid = this.companyContext.currentCompanyId();
    this.service
      .create({
        ...val,
        financeBookId: val.financeBookId || null,
        costCenterId: val.costCenterId || null,
        companyId: cid!,
      } as any)
      .subscribe({
        next: () => {
          this.toaster.success('::SuccessfullySaved');
          this.router.navigate(['/assets/value-adjustments']);
        },
        error: (err: any) => {
          this.toaster.error(extractAbpErrorMessage(err, '::SaveFailed'));
          this.isSaving.set(false);
        },
      });
  }
}
