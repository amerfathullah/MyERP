import { Component, inject, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { FormBuilder, FormArray, ReactiveFormsModule, Validators } from '@angular/forms';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { AutoValidationDirective } from '../../shared/directives/auto-validation.directive';
import { LoyaltyProgramService } from '../../proxy/sales/loyalty-program.service';
import { AccountService } from '../../proxy/accounting/account.service';
import { CostCenterService } from '../../proxy/accounting/cost-center.service';
import { HierarchyMasterDataService } from '../../proxy/core/hierarchy-master-data.service';
import type { AccountDto, CostCenterDto } from '../../proxy/accounting/models';
import type { HierarchyNodeDto } from '../../proxy/core/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-loyalty-program-form',
  standalone: true,
  imports: [CommonModule, RouterModule, ReactiveFormsModule, PageModule, LocalizationPipe, AutoValidationDirective],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="(isEditMode ? '::EditLoyaltyProgram' : '::NewLoyaltyProgram') | abpLocalization">
      <form [formGroup]="form" (ngSubmit)="save()">
        <div class="card mb-3"><div class="card-body">
          <h6 class="card-title">{{ '::ProgramDetails' | abpLocalization }}</h6>
          <div class="row g-3">
            <div class="col-md-6">
              <label class="form-label">{{ '::Name' | abpLocalization }} <span class="text-danger">*</span></label>
              <input type="text" class="form-control" formControlName="name">
            </div>
            <div class="col-md-3">
              <label class="form-label">{{ '::ConversionFactor' | abpLocalization }} <span class="text-danger">*</span></label>
              <input type="number" class="form-control" formControlName="conversionFactor" step="0.01">
              <small class="text-muted">{{ '::PointsFormulaHint' | abpLocalization }}</small>
            </div>
            <div class="col-md-3">
              <label class="form-label">{{ '::ExpiryDays' | abpLocalization }}</label>
              <input type="number" class="form-control" formControlName="expiryDurationDays" min="0">
              <small class="text-muted">{{ '::ZeroNeverExpires' | abpLocalization }}</small>
            </div>
            <div class="col-md-3">
              <label class="form-label">{{ '::FromDate' | abpLocalization }}</label>
              <input type="date" class="form-control" formControlName="fromDate">
            </div>
            <div class="col-md-3">
              <label class="form-label">{{ '::ToDate' | abpLocalization }}</label>
              <input type="date" class="form-control" formControlName="toDate">
            </div>
            <div class="col-md-3">
              <label class="form-label">{{ '::CustomerGroup' | abpLocalization }}</label>
              <select class="form-select" formControlName="customerGroupId">
                <option [ngValue]="null">— {{ '::All' | abpLocalization }} —</option>
                @for (g of customerGroups; track g.id) {
                  <option [value]="g.id">{{ g.name }}</option>
                }
              </select>
            </div>
            <div class="col-md-3">
              <label class="form-label">{{ '::Territory' | abpLocalization }}</label>
              <select class="form-select" formControlName="customerTerritoryId">
                <option [ngValue]="null">— {{ '::All' | abpLocalization }} —</option>
                @for (t of territories; track t.id) {
                  <option [value]="t.id">{{ t.name }}</option>
                }
              </select>
            </div>
            <div class="col-md-6">
              <label class="form-label">{{ '::ExpenseAccount' | abpLocalization }}</label>
              <select class="form-select" formControlName="expenseAccountId">
                <option [ngValue]="null">— {{ '::DefaultCompanyAccount' | abpLocalization }} —</option>
                @for (a of expenseAccounts; track a.id) {
                  <option [value]="a.id">{{ a.accountCode ? (a.accountCode + ' - ') : '' }}{{ a.accountName }}</option>
                }
              </select>
            </div>
            <div class="col-md-6">
              <label class="form-label">{{ '::CostCenter' | abpLocalization }}</label>
              <select class="form-select" formControlName="costCenterId">
                <option [ngValue]="null">— {{ '::None' | abpLocalization }} —</option>
                @for (cc of costCenters; track cc.id) {
                  <option [value]="cc.id">{{ cc.name }}</option>
                }
              </select>
            </div>
            <div class="col-md-6 d-flex align-items-center gap-4">
              <div class="form-check form-switch">
                <input class="form-check-input" type="checkbox" id="autoOptIn" formControlName="autoOptIn">
                <label class="form-check-label" for="autoOptIn">{{ '::AutoOptIn' | abpLocalization }}</label>
              </div>
              @if (isEditMode) {
                <div class="form-check form-switch">
                  <input class="form-check-input" type="checkbox" id="isEnabled" formControlName="isEnabled">
                  <label class="form-check-label" for="isEnabled">{{ '::Active' | abpLocalization }}</label>
                </div>
              }
            </div>
          </div>
          <small class="text-muted d-block mt-1">{{ '::AutoOptInHint' | abpLocalization }}</small>
        </div></div>

        <div class="card mb-3"><div class="card-body">
          <div class="d-flex justify-content-between align-items-center mb-3">
            <h6 class="card-title mb-0">{{ '::Tiers' | abpLocalization }}</h6>
            <button type="button" class="btn btn-outline-primary btn-sm" (click)="addTier()">
              <i class="fa fa-plus me-1"></i>{{ '::AddTier' | abpLocalization }}
            </button>
          </div>
          @if (tiers.length === 0) {
            <p class="text-muted">{{ '::AddAtLeastOneTierHint' | abpLocalization }}</p>
          }
          @if (tiers.length > 0) {
          <table class="table table-sm">
            <thead><tr>
              <th>{{ '::TierName' | abpLocalization }}</th>
              <th>{{ '::MinSpent' | abpLocalization }}</th>
              <th>{{ '::CollectionFactor' | abpLocalization }}</th>
              <th>{{ '::RedemptionFactor' | abpLocalization }}</th>
              <th></th>
            </tr></thead>
            <tbody>
              @for (tier of tiers.controls; track tier; let i = $index) {
                <tr [formGroup]="$any(tier)">
                  <td><input type="text" class="form-control form-control-sm" formControlName="tierName"></td>
                  <td><input type="number" class="form-control form-control-sm" formControlName="minSpent" step="100" min="0"></td>
                  <td><input type="number" class="form-control form-control-sm" formControlName="collectionFactor" step="0.1" min="0.01"></td>
                  <td><input type="number" class="form-control form-control-sm" formControlName="redemptionFactor" step="0.001" min="0"></td>
                  <td><button type="button" class="btn btn-sm btn-outline-danger" (click)="removeTier(i)"><i class="fa fa-trash"></i></button></td>
                </tr>
              }
            </tbody>
          </table>
          }
        </div></div>

        <div class="d-flex gap-2">
          <button type="submit" class="btn btn-primary" [disabled]="!form.valid || saving">
            <i class="fa fa-save me-1"></i>{{ '::Save' | abpLocalization }}
          </button>
          <a class="btn btn-outline-secondary" [routerLink]="isEditMode && entityId ? ['/sales/loyalty-programs', entityId] : ['/sales/loyalty-programs']">
            {{ '::Cancel' | abpLocalization }}
          </a>
        </div>
      </form>
    </abp-page>
  `
})
export class LoyaltyProgramFormComponent implements OnInit {
  private fb = inject(FormBuilder);
  private service = inject(LoyaltyProgramService);
  private accountService = inject(AccountService, { optional: true });
  private costCenterService = inject(CostCenterService, { optional: true });
  private hierarchyService = inject(HierarchyMasterDataService, { optional: true });
  private router = inject(Router);
  private route = inject(ActivatedRoute);
  private toaster = inject(ToasterService);
  private companyContext = inject(CompanyContextService);

  isEditMode = false;
  entityId: string | null = null;
  saving = false;
  expenseAccounts: AccountDto[] = [];
  costCenters: CostCenterDto[] = [];
  customerGroups: HierarchyNodeDto[] = [];
  territories: HierarchyNodeDto[] = [];

  form = this.fb.group({
    companyId: ['', Validators.required],
    name: ['', Validators.required],
    conversionFactor: [10, [Validators.required, Validators.min(0.01)]],
    expiryDurationDays: [365, [Validators.required, Validators.min(0)]],
    isEnabled: [true],
    fromDate: [null as string | null],
    toDate: [null as string | null],
    autoOptIn: [false],
    customerGroupId: [null as string | null],
    customerTerritoryId: [null as string | null],
    expenseAccountId: [null as string | null],
    costCenterId: [null as string | null],
    tiers: this.fb.array([])
  });

  get tiers() { return this.form.get('tiers') as FormArray; }

  ngOnInit() {
    this.entityId = this.route.snapshot.paramMap.get('id');
    this.isEditMode = !!this.entityId;

    const cid = this.companyContext.currentCompanyId();
    if (cid) {
      this.form.patchValue({ companyId: cid });
      this.loadCompanyLookups(cid);
    }

    this.hierarchyService?.getCustomerGroups().subscribe({
      next: groups => this.customerGroups = groups ?? [],
      error: () => {},
    });
    this.hierarchyService?.getTerritories().subscribe({
      next: t => this.territories = t ?? [],
      error: () => {},
    });

    if (this.isEditMode && this.entityId) {
      this.service.get(this.entityId).subscribe({
        next: program => {
          if (program.companyId && program.companyId !== cid) {
            this.loadCompanyLookups(program.companyId);
          }
          this.form.patchValue({
            companyId: program.companyId ?? cid ?? '',
            name: program.name ?? '',
            conversionFactor: program.conversionFactor ?? 10,
            expiryDurationDays: program.expiryDurationDays ?? 0,
            isEnabled: program.isEnabled ?? true,
            fromDate: program.fromDate ? program.fromDate.split('T')[0] : null,
            toDate: program.toDate ? program.toDate.split('T')[0] : null,
            autoOptIn: program.autoOptIn ?? false,
            customerGroupId: program.customerGroupId ?? null,
            customerTerritoryId: program.customerTerritoryId ?? null,
            expenseAccountId: program.expenseAccountId ?? null,
            costCenterId: program.costCenterId ?? null,
          });
          this.tiers.clear();
          const loadedTiers = program.tiers ?? [];
          if (loadedTiers.length > 0) {
            for (const t of loadedTiers) {
              this.tiers.push(this.fb.group({
                tierName: [t.tierName ?? '', Validators.required],
                minSpent: [t.minSpent ?? 0, [Validators.required, Validators.min(0)]],
                collectionFactor: [t.collectionFactor ?? 1, [Validators.required, Validators.min(0.01)]],
                redemptionFactor: [t.redemptionFactor ?? 0.01, [Validators.required, Validators.min(0)]]
              }));
            }
          } else {
            this.addTier();
          }
          this.form.markAsPristine();
        },
        error: err => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')),
      });
    } else {
      this.addTier(); // Start with one default tier
    }
  }

  private loadCompanyLookups(companyId: string) {
    this.accountService?.getList({ companyId, skipCount: 0, maxResultCount: 300, sorting: '' } as any).subscribe({
      next: res => {
        this.expenseAccounts = (res.items ?? []).filter(a => !a.isGroup && a.isActive !== false);
      },
      error: () => {},
    });
    this.costCenterService?.getList({ companyId, skipCount: 0, maxResultCount: 200, sorting: '' } as any).subscribe({
      next: res => {
        this.costCenters = (res.items ?? []).filter(c => !c.isGroup && c.isActive !== false);
      },
      error: () => {},
    });
  }

  addTier() {
    this.tiers.push(this.fb.group({
      tierName: ['', Validators.required],
      minSpent: [this.tiers.length === 0 ? 0 : 1000, [Validators.required, Validators.min(0)]],
      collectionFactor: [1, [Validators.required, Validators.min(0.01)]],
      redemptionFactor: [0.01, [Validators.required, Validators.min(0)]]
    }));
  }

  removeTier(index: number) { this.tiers.removeAt(index); }

  save() {
    if (!this.form.valid || this.saving) return;
    const raw = this.form.getRawValue();
    const trimmedName = (raw.name ?? '').trim();
    if (!trimmedName) return;
    if (raw.fromDate && raw.toDate && raw.fromDate > raw.toDate) {
      this.toaster.error('::MyERP:00011');
      return;
    }
    const tiers = (raw.tiers ?? []).map((t: any) => ({
      ...t,
      tierName: (t.tierName ?? '').trim(),
    }));
    if (tiers.length === 0 || tiers.some((t: any) => !t.tierName)) {
      this.toaster.error('::AddAtLeastOneTierHint');
      return;
    }

    this.saving = true;
    const payload: any = {
      ...raw,
      name: trimmedName,
      tiers,
      fromDate: raw.fromDate || null,
      toDate: raw.toDate || null,
      customerGroupId: raw.customerGroupId || null,
      customerTerritoryId: raw.customerTerritoryId || null,
      expenseAccountId: raw.expenseAccountId || null,
      costCenterId: raw.costCenterId || null,
    };

    const req$ = this.isEditMode && this.entityId
      ? this.service.update(this.entityId, payload)
      : this.service.create(payload);

    req$.subscribe({
      next: (saved) => {
        this.saving = false;
        this.form.markAsPristine();
        this.toaster.success(this.isEditMode ? '::SuccessfullyUpdated' : '::SuccessfullyCreated');
        this.router.navigate(saved?.id ? ['/sales/loyalty-programs', saved.id] : ['/sales/loyalty-programs']);
      },
      error: (err) => {
        this.saving = false;
        this.toaster.error(extractAbpErrorMessage(err, '::FailedToSaveLoyaltyProgram'));
      }
    });
  }

  hasUnsavedChanges(): boolean { return this.form.dirty && !this.saving; }
}
