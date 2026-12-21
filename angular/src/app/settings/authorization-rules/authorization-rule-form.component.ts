import { ChangeDetectionStrategy, Component, inject, OnInit, signal } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormBuilder, ReactiveFormsModule, Validators } from '@angular/forms';
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { AuthorizationRuleService } from '../../proxy/core/authorization-rule.service';
import { AuthorizationBasedOn } from '../../proxy/core/authorization-based-on.enum';
import { CompanyService } from '../../proxy/core/company.service';
import type { CompanyDto, CreateAuthorizationRuleDto, UpdateAuthorizationRuleDto } from '../../proxy/core/models';
import { CustomerService } from '../../proxy/sales/customer.service';
import type { CustomerDto } from '../../proxy/sales/models';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

const PURCHASE_TRANSACTION_TYPES = new Set([
  'PurchaseOrder',
  'PurchaseReceipt',
  'PurchaseInvoice',
]);

@Component({
  selector: 'app-authorization-rule-form',
  standalone: true,
  imports: [CommonModule, ReactiveFormsModule, RouterModule, PageModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <abp-page [title]="(isEdit ? '::EditRule' : '::NewRule') | abpLocalization">
      <div class="d-flex justify-content-end mb-3">
        <a class="btn btn-outline-secondary btn-sm" routerLink="/settings/authorization-rules">
          <i class="fa fa-arrow-left me-1"></i>{{ '::Back' | abpLocalization }}
        </a>
      </div>

      @if (loading()) {
        <div class="text-center py-5"><i class="fa fa-spinner fa-spin fa-2x"></i></div>
      } @else {
        <form [formGroup]="form" (ngSubmit)="save()">
          <div class="card">
            <div class="card-body">
              <div class="row g-3">
                <div class="col-md-6">
                  <label class="form-label" for="ar-company">{{ '::Company' | abpLocalization }}</label>
                  <select id="ar-company" class="form-select" formControlName="companyId">
                    <option value="">{{ '::Global' | abpLocalization }}</option>
                    @for (c of companies(); track c.id) {
                      <option [value]="c.id">{{ c.name }}</option>
                    }
                  </select>
                </div>

                <div class="col-md-6">
                  <label class="form-label" for="ar-tx-type">{{ '::TransactionType' | abpLocalization }} *</label>
                  <select id="ar-tx-type" class="form-select" formControlName="transactionType" (change)="onTransactionTypeChange()">
                    @for (t of transactionTypes; track t) {
                      <option [value]="t">{{ t }}</option>
                    }
                  </select>
                </div>

                <div class="col-md-6">
                  <label class="form-label" for="ar-based-on">{{ '::BasedOn' | abpLocalization }} *</label>
                  <select id="ar-based-on" class="form-select" formControlName="basedOn">
                    @for (opt of availableBasedOnOptions(); track opt.value) {
                      <option [ngValue]="opt.value">{{ opt.label }}</option>
                    }
                  </select>
                </div>

                <div class="col-md-6">
                  <label class="form-label" for="ar-threshold">
                    {{ '::Threshold' | abpLocalization }} *
                    @if (isDiscountRule) { <span>(%)</span> }
                  </label>
                  <input
                    id="ar-threshold"
                    type="number"
                    class="form-control"
                    formControlName="thresholdValue"
                    min="0"
                    [max]="isDiscountRule ? 100 : null"
                    step="0.01"
                  />
                </div>

                @if (isCustomerwiseDiscount) {
                  <div class="col-md-6">
                    <label class="form-label" for="ar-customer">{{ '::Customer' | abpLocalization }} *</label>
                    <select id="ar-customer" class="form-select" formControlName="customerId">
                      <option value="">—</option>
                      @for (cust of customers(); track cust.id) {
                        <option [value]="cust.id">{{ cust.customerCode ? (cust.customerCode + ' - ') : '' }}{{ cust.name }}</option>
                      }
                    </select>
                  </div>
                }

                <div class="col-md-6">
                  <label class="form-label" for="ar-system-role">{{ '::Role' | abpLocalization }} ({{ '::Scope' | abpLocalization }})</label>
                  <input id="ar-system-role" type="text" class="form-control" formControlName="systemRole" placeholder="e.g. Sales User" />
                </div>

                <div class="col-md-6">
                  <label class="form-label" for="ar-approving-role">{{ '::ApprovingRole' | abpLocalization }} *</label>
                  <input id="ar-approving-role" type="text" class="form-control" formControlName="approvingRole" placeholder="e.g. Sales Manager" />
                </div>
              </div>

              @if (validationError()) {
                <div class="alert alert-danger mt-3 mb-0">{{ validationError() }}</div>
              }
            </div>
            <div class="card-footer d-flex justify-content-end gap-2">
              <a class="btn btn-outline-secondary" routerLink="/settings/authorization-rules">{{ '::Cancel' | abpLocalization }}</a>
              <button type="submit" class="btn btn-primary" [disabled]="saving() || form.invalid">
                @if (saving()) { <i class="fa fa-spinner fa-spin me-1"></i> }
                {{ '::Save' | abpLocalization }}
              </button>
            </div>
          </div>
        </form>
      }
    </abp-page>
  `,
})
export class AuthorizationRuleFormComponent implements OnInit {
  private fb = inject(FormBuilder);
  private route = inject(ActivatedRoute);
  private router = inject(Router);
  private authRuleService = inject(AuthorizationRuleService);
  private companyService = inject(CompanyService);
  private customerService = inject(CustomerService);
  private companyContext = inject(CompanyContextService);
  private toaster = inject(ToasterService);

  readonly transactionTypes = [
    'SalesOrder',
    'SalesInvoice',
    'DeliveryNote',
    'Quotation',
    'PurchaseOrder',
    'PurchaseReceipt',
    'PurchaseInvoice',
    'StockEntry',
    'JournalEntry',
    'PaymentEntry',
    'ExpenseClaim',
  ];

  readonly allBasedOnOptions = [
    { value: AuthorizationBasedOn.GrandTotal, label: 'Grand Total' },
    { value: AuthorizationBasedOn.AverageDiscount, label: 'Average Discount (%)' },
    { value: AuthorizationBasedOn.CustomerwiseDiscount, label: 'Customer-wise Discount (%)' },
    { value: AuthorizationBasedOn.ItemwiseDiscount, label: 'Item-wise Discount (%)' },
    { value: AuthorizationBasedOn.ItemGroupWiseDiscount, label: 'Item Group-wise Discount (%)' },
  ];

  isEdit = false;
  ruleId: string | null = null;
  loading = signal(false);
  saving = signal(false);
  validationError = signal<string | null>(null);
  companies = signal<CompanyDto[]>([]);
  customers = signal<CustomerDto[]>([]);

  form = this.fb.group({
    companyId: [''],
    transactionType: ['SalesOrder', Validators.required],
    basedOn: [AuthorizationBasedOn.GrandTotal, Validators.required],
    thresholdValue: [0, [Validators.required, Validators.min(0)]],
    systemRole: [''],
    approvingRole: ['', Validators.required],
    customerId: [''],
  });

  get isDiscountRule(): boolean {
    const b = this.form.getRawValue().basedOn;
    return b !== AuthorizationBasedOn.GrandTotal;
  }

  get isCustomerwiseDiscount(): boolean {
    return this.form.getRawValue().basedOn === AuthorizationBasedOn.CustomerwiseDiscount;
  }

  availableBasedOnOptions() {
    const tx = this.form.getRawValue().transactionType ?? '';
    if (PURCHASE_TRANSACTION_TYPES.has(tx)) {
      return this.allBasedOnOptions.filter(o => o.value === AuthorizationBasedOn.GrandTotal);
    }
    return this.allBasedOnOptions;
  }

  ngOnInit(): void {
    this.companyService.getList({ maxResultCount: 100, skipCount: 0, sorting: '' }).subscribe({
      next: res => this.companies.set(res.items ?? []),
    });
    this.customerService.getList({ maxResultCount: 200, skipCount: 0, sorting: '' }).subscribe({
      next: res => this.customers.set(res.items ?? []),
    });

    this.ruleId = this.route.snapshot.paramMap.get('id');
    if (this.ruleId) {
      this.isEdit = true;
      this.loading.set(true);
      this.authRuleService.get(this.ruleId).subscribe({
        next: rule => {
          this.form.patchValue({
            companyId: rule.companyId ?? '',
            transactionType: rule.transactionType ?? 'SalesOrder',
            basedOn: this.parseBasedOn(rule.basedOn),
            thresholdValue: rule.thresholdValue ?? 0,
            systemRole: rule.systemRole ?? '',
            approvingRole: rule.approvingRole ?? '',
            customerId: rule.customerId ?? '',
          });
          this.form.get('companyId')?.disable();
          this.form.get('transactionType')?.disable();
          this.form.get('basedOn')?.disable();
          this.loading.set(false);
        },
        error: (err: any) => {
          this.loading.set(false);
          this.toaster.error(extractAbpErrorMessage(err, '::Error'));
        },
      });
    } else {
      const activeCompanyId = this.companyContext.currentCompanyId();
      if (activeCompanyId) {
        this.form.patchValue({ companyId: activeCompanyId });
      }
    }
  }

  onTransactionTypeChange(): void {
    const tx = this.form.getRawValue().transactionType ?? '';
    if (PURCHASE_TRANSACTION_TYPES.has(tx) && this.isDiscountRule) {
      this.form.patchValue({ basedOn: AuthorizationBasedOn.GrandTotal, customerId: '' });
    }
  }

  save(): void {
    this.validationError.set(null);
    if (this.form.invalid) return;

    const raw = this.form.getRawValue();
    const systemRole = raw.systemRole?.trim() || null;
    const approvingRole = raw.approvingRole?.trim() || null;

    if (!approvingRole) {
      this.validationError.set('Approving role is required.');
      return;
    }
    if (systemRole && systemRole.toLowerCase() === approvingRole.toLowerCase()) {
      this.validationError.set('System role and approving role cannot be the same.');
      return;
    }
    const threshold = Number(raw.thresholdValue ?? 0);
    if (this.isDiscountRule && (threshold < 0 || threshold > 100)) {
      this.validationError.set('Discount threshold must be between 0 and 100.');
      return;
    }
    if (this.isCustomerwiseDiscount && !raw.customerId) {
      this.validationError.set('Customer is required for Customer-wise Discount rules.');
      return;
    }

    this.saving.set(true);
    if (this.isEdit && this.ruleId) {
      const payload: UpdateAuthorizationRuleDto = {
        thresholdValue: threshold,
        systemRole,
        approvingRole,
        customerId: raw.customerId || null,
      };
      this.authRuleService.update(this.ruleId, payload).subscribe({
        next: () => {
          this.saving.set(false);
          this.toaster.success('::SuccessfullyUpdated');
          this.router.navigate(['/settings/authorization-rules']);
        },
        error: (err: any) => {
          this.saving.set(false);
          this.toaster.error(extractAbpErrorMessage(err, '::Error'));
        },
      });
    } else {
      const payload: CreateAuthorizationRuleDto = {
        companyId: raw.companyId || null,
        transactionType: raw.transactionType ?? 'SalesOrder',
        basedOn: raw.basedOn ?? AuthorizationBasedOn.GrandTotal,
        thresholdValue: threshold,
        systemRole,
        approvingRole,
        customerId: raw.customerId || null,
      };
      this.authRuleService.create(payload).subscribe({
        next: () => {
          this.saving.set(false);
          this.toaster.success('::SuccessfullyCreated');
          this.router.navigate(['/settings/authorization-rules']);
        },
        error: (err: any) => {
          this.saving.set(false);
          this.toaster.error(extractAbpErrorMessage(err, '::Error'));
        },
      });
    }
  }

  private parseBasedOn(value?: string | number): AuthorizationBasedOn {
    if (typeof value === 'number') return value as AuthorizationBasedOn;
    switch (value) {
      case 'AverageDiscount':
        return AuthorizationBasedOn.AverageDiscount;
      case 'CustomerwiseDiscount':
        return AuthorizationBasedOn.CustomerwiseDiscount;
      case 'ItemwiseDiscount':
        return AuthorizationBasedOn.ItemwiseDiscount;
      case 'ItemGroupWiseDiscount':
        return AuthorizationBasedOn.ItemGroupWiseDiscount;
      default:
        return AuthorizationBasedOn.GrandTotal;
    }
  }
}
