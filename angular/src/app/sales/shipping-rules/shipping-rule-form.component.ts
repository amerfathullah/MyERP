import { Component, OnInit, inject, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { FormBuilder, FormArray, ReactiveFormsModule, Validators } from '@angular/forms';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { AutoValidationDirective } from '../../shared/directives/auto-validation.directive';
import { ShippingRuleService } from '../../proxy/sales/shipping-rule.service';
import { CompanyService } from '../../proxy/core/company.service';
import { MasterDataService } from '../../proxy/core/master-data.service';
import { AccountService } from '../../proxy/accounting/account.service';
import { ProjectService } from '../../proxy/projects/project.service';
import type { CompanyDto, CostCenterLookupDto } from '../../proxy/core/models';
import type { AccountDto } from '../../proxy/accounting/models';
import type { ProjectDto } from '../../proxy/projects/models';
import type { CreateShippingRuleDto, UpdateShippingRuleDto } from '../../proxy/sales/models';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-shipping-rule-form',
  standalone: true,
  imports: [CommonModule, RouterModule, ReactiveFormsModule, PageModule, LocalizationPipe, AutoValidationDirective],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="(isEditMode ? '::EditShippingRule' : '::NewShippingRule') | abpLocalization">
      <form [formGroup]="form" (ngSubmit)="save()">
        <div class="card mb-3"><div class="card-body">
          <h6 class="card-title">{{ '::RuleDetails' | abpLocalization }}</h6>
          <div class="row g-3">
            <div class="col-md-4">
              <label class="form-label">{{ '::Company' | abpLocalization }} *</label>
              <select class="form-select" formControlName="companyId" (change)="onCompanyChange()">
                <option value="">{{ '::SelectCompany' | abpLocalization }}</option>
                @for (c of companies(); track c.id) {
                  <option [value]="c.id">{{ c.name }}</option>
                }
              </select>
            </div>
            <div class="col-md-4">
              <label class="form-label">{{ '::Label' | abpLocalization }} *</label>
              <input type="text" class="form-control" formControlName="label">
            </div>
            <div class="col-md-2">
              <label class="form-label">{{ '::Type' | abpLocalization }}</label>
              <select class="form-select" formControlName="ruleType">
                <option [ngValue]="0">{{ '::Selling' | abpLocalization }}</option>
                <option [ngValue]="1">{{ '::Buying' | abpLocalization }}</option>
              </select>
            </div>
            <div class="col-md-2">
              <label class="form-label">{{ '::Mode' | abpLocalization }}</label>
              <select class="form-select" formControlName="calculationMode">
                <option [ngValue]="0">{{ '::Fixed' | abpLocalization }}</option>
                <option [ngValue]="1">{{ '::BasedOnNetTotal' | abpLocalization }}</option>
                <option [ngValue]="2">{{ '::BasedOnNetWeight' | abpLocalization }}</option>
              </select>
            </div>
          </div>

          <div class="row g-3 mt-1">
            <div class="col-md-4">
              <label class="form-label">{{ '::Account' | abpLocalization }} *</label>
              <select class="form-select" formControlName="accountId">
                <option value="">{{ '::SelectAccount' | abpLocalization }}</option>
                @for (acc of accounts(); track acc.id) {
                  <option [value]="acc.id">{{ acc.accountCode }} — {{ acc.accountName }}</option>
                }
              </select>
            </div>
            <div class="col-md-3">
              <label class="form-label">{{ '::CostCenter' | abpLocalization }} <span class="text-muted small">({{ '::Optional' | abpLocalization }})</span></label>
              <select class="form-select" formControlName="costCenterId">
                <option value="">—</option>
                @for (cc of costCenters(); track cc.id) {
                  <option [value]="cc.id">{{ cc.name }}</option>
                }
              </select>
            </div>
            <div class="col-md-3">
              <label class="form-label">{{ '::Project' | abpLocalization }} <span class="text-muted small">({{ '::Optional' | abpLocalization }})</span></label>
              <select class="form-select" formControlName="projectId">
                <option value="">—</option>
                @for (proj of projects(); track proj.id) {
                  <option [value]="proj.id">{{ proj.projectName }}</option>
                }
              </select>
            </div>
            @if (form.get('calculationMode')?.value === 0) {
              <div class="col-md-2">
                <label class="form-label">{{ '::FixedAmount' | abpLocalization }}</label>
                <input type="number" class="form-control" formControlName="fixedAmount" min="0" step="0.01">
              </div>
            }
          </div>

          <div class="form-check mt-3">
            <input id="srIsEnabled" type="checkbox" class="form-check-input" formControlName="isEnabled">
            <label for="srIsEnabled" class="form-check-label">{{ '::Enabled' | abpLocalization }}</label>
          </div>
        </div></div>

        @if (form.get('calculationMode')?.value !== 0) {
          <div class="card mb-3"><div class="card-body">
            <div class="d-flex justify-content-between align-items-center mb-3">
              <h6 class="card-title mb-0">{{ '::ConditionsForTieredModes' | abpLocalization }}</h6>
              <button type="button" class="btn btn-outline-primary btn-sm" (click)="addCondition()">
                <i class="fa fa-plus me-1"></i>{{ '::AddCondition' | abpLocalization }}
              </button>
            </div>
            @if (conditions.length > 0) {
              <table class="table table-sm align-middle">
                <thead><tr>
                  <th>{{ '::From' | abpLocalization }}</th>
                  <th>{{ '::ToZeroCatchAll' | abpLocalization }}</th>
                  <th>{{ '::Amount' | abpLocalization }}</th>
                  <th style="width: 48px"></th>
                </tr></thead>
                <tbody>
                  @for (cond of conditions.controls; track cond; let i = $index) {
                    <tr [formGroup]="$any(cond)">
                      <td><input type="number" class="form-control form-control-sm" min="0" step="0.01" formControlName="fromValue"></td>
                      <td><input type="number" class="form-control form-control-sm" min="0" step="0.01" formControlName="toValue"></td>
                      <td><input type="number" class="form-control form-control-sm" min="0" step="0.01" formControlName="shippingAmount"></td>
                      <td><button type="button" class="btn btn-sm btn-outline-danger" (click)="conditions.removeAt(i)"><i class="fa fa-trash"></i></button></td>
                    </tr>
                  }
                </tbody>
              </table>
            }
          </div></div>
        }

        <div class="card mb-3"><div class="card-body">
          <h6 class="card-title">{{ '::Countries' | abpLocalization }} {{ '::LeaveEmptyForGlobal' | abpLocalization }}</h6>
          <div class="d-flex gap-2 align-items-center">
            <input type="text" class="form-control form-control-sm" style="max-width:120px" [placeholder]="'::Placeholder:CountryCode' | abpLocalization" #countryInput>
            <button type="button" class="btn btn-outline-primary btn-sm" (click)="addCountry(countryInput)">{{ '::Add' | abpLocalization }}</button>
          </div>
          @if (countries.length > 0) {
            <div class="mt-2 d-flex gap-1 flex-wrap">
              @for (c of countries; track $index; let i = $index) {
                <span class="badge bg-light text-dark border">{{ c }} <i class="fa fa-times ms-1 cursor-pointer" (click)="removeCountry(i)"></i></span>
              }
            </div>
          }
        </div></div>

        <div class="d-flex gap-2">
          <button type="submit" class="btn btn-primary" [disabled]="!form.valid || saving">
            <i class="fa fa-save me-1"></i>{{ '::Save' | abpLocalization }}
          </button>
          <a class="btn btn-outline-secondary" [routerLink]="isEditMode ? ['/sales/shipping-rules', editId] : ['/sales/shipping-rules']">{{ '::Cancel' | abpLocalization }}</a>
        </div>
      </form>
    </abp-page>
  `
})
export class ShippingRuleFormComponent implements OnInit {
  private fb = inject(FormBuilder);
  private service = inject(ShippingRuleService);
  private companyService = inject(CompanyService);
  private masterDataService = inject(MasterDataService);
  private accountService = inject(AccountService);
  private projectService = inject(ProjectService);
  private companyContext = inject(CompanyContextService);
  private router = inject(Router);
  private route = inject(ActivatedRoute, { optional: true });
  private toaster = inject(ToasterService);

  editId: string | null = null;
  isEditMode = false;
  saving = false;
  countries: string[] = [];

  companies = signal<CompanyDto[]>([]);
  accounts = signal<AccountDto[]>([]);
  costCenters = signal<CostCenterLookupDto[]>([]);
  projects = signal<ProjectDto[]>([]);

  form = this.fb.group({
    label: ['', Validators.required],
    companyId: ['', Validators.required],
    accountId: ['', Validators.required],
    costCenterId: [''],
    projectId: [''],
    ruleType: [0],
    calculationMode: [0],
    fixedAmount: [0, Validators.min(0)],
    isEnabled: [true],
    conditions: this.fb.array([])
  });

  get conditions() { return this.form.get('conditions') as FormArray; }

  ngOnInit(): void {
    this.editId = this.route?.snapshot?.paramMap?.get('id') ?? null;
    this.isEditMode = !!this.editId;

    const defaultCompanyId = this.companyContext.currentCompanyId() ?? '';
    if (defaultCompanyId && !this.isEditMode) {
      this.form.patchValue({ companyId: defaultCompanyId });
      this.loadCompanyLookups(defaultCompanyId);
    }

    this.companyService.getList({ skipCount: 0, maxResultCount: 100, sorting: '' }).subscribe({
      next: res => {
        const list = res.items ?? [];
        this.companies.set(list);
        if (!this.isEditMode && !this.form.value.companyId && list.length > 0 && list[0].id) {
          this.form.patchValue({ companyId: list[0].id });
          this.loadCompanyLookups(list[0].id);
        }
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')),
    });

    if (this.editId) {
      this.form.get('companyId')?.disable();
      this.loadExisting(this.editId);
    }
  }

  private loadExisting(id: string): void {
    this.service.get(id).subscribe({
      next: rule => {
        const companyId = rule.companyId ?? '';
        this.form.patchValue({
          label: rule.label ?? '',
          companyId,
          accountId: rule.accountId ?? '',
          costCenterId: rule.costCenterId ?? '',
          projectId: rule.projectId ?? '',
          ruleType: this.parseRuleType(rule.ruleType),
          calculationMode: this.parseCalculationMode(rule.calculationMode),
          fixedAmount: rule.shippingAmount ?? 0,
          isEnabled: rule.isEnabled ?? true,
        });
        this.conditions.clear();
        for (const c of rule.conditions ?? []) {
          this.conditions.push(this.fb.group({
            fromValue: [c.fromValue ?? 0, [Validators.required, Validators.min(0)]],
            toValue: [c.toValue ?? 0, [Validators.min(0)]],
            shippingAmount: [c.shippingAmount ?? 0, [Validators.required, Validators.min(0)]],
          }));
        }
        this.countries = [...(rule.countries ?? [])];
        if (companyId) {
          this.loadCompanyLookups(companyId);
        }
        this.form.markAsPristine();
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')),
    });
  }

  onCompanyChange(): void {
    const companyId = this.form.getRawValue().companyId ?? '';
    this.form.patchValue({ accountId: '', costCenterId: '', projectId: '' });
    this.loadCompanyLookups(companyId);
  }

  private loadCompanyLookups(companyId: string): void {
    if (!companyId) {
      this.accounts.set([]);
      this.costCenters.set([]);
      this.projects.set([]);
      return;
    }

    this.accountService.getList({ companyId, skipCount: 0, maxResultCount: 500 } as any).subscribe({
      next: res => {
        const leafActive = (res.items ?? []).filter(a => !a.isGroup && a.isActive !== false);
        this.accounts.set(leafActive);
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')),
    });

    this.masterDataService.getCostCenters(companyId).subscribe({
      next: list => this.costCenters.set(list ?? []),
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')),
    });

    this.projectService.getList({ companyId, skipCount: 0, maxResultCount: 200 } as any).subscribe({
      next: res => this.projects.set(res.items ?? []),
      error: () => this.projects.set([]),
    });
  }

  addCondition() {
    this.conditions.push(this.fb.group({
      fromValue: [0, [Validators.required, Validators.min(0)]],
      toValue: [0, [Validators.min(0)]],
      shippingAmount: [0, [Validators.required, Validators.min(0)]],
    }));
    this.form.markAsDirty();
  }

  addCountry(input: HTMLInputElement) {
    const val = input.value.trim().toUpperCase();
    if (val && val.length <= 3 && !this.countries.includes(val)) {
      this.countries.push(val);
      input.value = '';
      this.form.markAsDirty();
    }
  }

  removeCountry(index: number) {
    this.countries.splice(index, 1);
    this.form.markAsDirty();
  }

  save() {
    if (!this.form.valid) return;
    this.saving = true;
    const raw = this.form.getRawValue();
    const conds = (raw.conditions ?? []).map((c: any) => ({
      fromValue: Number(c.fromValue) || 0,
      toValue: Number(c.toValue) || 0,
      shippingAmount: Number(c.shippingAmount) || 0,
    }));

    if (this.isEditMode && this.editId) {
      const dto: UpdateShippingRuleDto = {
        label: raw.label ?? '',
        accountId: raw.accountId ?? '',
        costCenterId: raw.costCenterId || null,
        projectId: raw.projectId || null,
        ruleType: Number(raw.ruleType) || 0,
        calculationMode: Number(raw.calculationMode) || 0,
        fixedAmount: Number(raw.fixedAmount) || 0,
        isEnabled: raw.isEnabled !== false,
        conditions: conds,
        countries: this.countries,
      };
      this.service.update(this.editId, dto).subscribe({
        next: () => {
          this.form.markAsPristine();
          this.toaster.success('::SuccessfullyUpdated');
          this.router.navigate(['/sales/shipping-rules', this.editId]);
        },
        error: (err) => {
          this.saving = false;
          this.toaster.error(extractAbpErrorMessage(err, '::FailedToSaveShippingRule'));
        },
      });
      return;
    }

    const dto: CreateShippingRuleDto = {
      label: raw.label ?? '',
      companyId: raw.companyId ?? '',
      accountId: raw.accountId ?? '',
      costCenterId: raw.costCenterId || null,
      projectId: raw.projectId || null,
      ruleType: Number(raw.ruleType) || 0,
      calculationMode: Number(raw.calculationMode) || 0,
      fixedAmount: Number(raw.fixedAmount) || 0,
      isEnabled: raw.isEnabled !== false,
      conditions: conds,
      countries: this.countries,
    };
    this.service.create(dto).subscribe({
      next: () => {
        this.form.markAsPristine();
        this.toaster.success('::SuccessfullyCreated');
        this.router.navigate(['/sales/shipping-rules']);
      },
      error: (err) => {
        this.saving = false;
        this.toaster.error(extractAbpErrorMessage(err, '::FailedToSaveShippingRule'));
      },
    });
  }

  hasUnsavedChanges(): boolean { return this.form.dirty && !this.saving; }

  private parseRuleType(val: string | number | undefined): number {
    if (typeof val === 'number') return val;
    return val === 'Buying' ? 1 : 0;
  }

  private parseCalculationMode(val: string | number | undefined): number {
    if (typeof val === 'number') return val;
    if (val === 'BasedOnNetTotal') return 1;
    if (val === 'BasedOnNetWeight') return 2;
    return 0;
  }
}
