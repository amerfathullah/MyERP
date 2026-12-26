import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { FormArray, FormBuilder, FormGroup, ReactiveFormsModule, Validators } from '@angular/forms';
import { LocalizationPipe } from '@abp/ng.core';
import { IdentityUserLookupService } from '@abp/ng.identity/proxy';
import type { UserData } from '@abp/ng.identity/proxy';
import { PosProfileService } from '../../proxy/sales/pos-profile.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import type { CustomerDto, PosProfileDto } from '../../proxy/sales/models';
import { LinkPickerComponent } from '../../shared/components/link-picker/link-picker.component';
import { map, Observable, of } from 'rxjs';
import { WarehouseService } from '../../proxy/inventory/warehouse.service';
import { ProjectService } from '../../proxy/projects/project.service';
import { EmailTemplateService } from '../../proxy/core/email-template.service';
import { ModeOfPaymentService } from '../../proxy/accounting/mode-of-payment.service';
import { AccountService } from '../../proxy/accounting/account.service';
import type { WarehouseDto } from '../../proxy/inventory/models';
import type { ProjectDto } from '../../proxy/projects/models';
import type { EmailTemplateDto } from '../../proxy/core/models';
import type { AccountDto, ModeOfPaymentDto } from '../../proxy/accounting/models';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { ToasterService } from '@abp/ng.theme.shared';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-pos-profile-form',
  standalone: true,
  imports: [CommonModule, RouterModule, ReactiveFormsModule, LocalizationPipe, LinkPickerComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <div class="card">
      <div class="card-header">
        <h5 class="mb-0">
          <i class="bi bi-shop me-2"></i>
          {{ (isEditMode ? 'MyERP::EditPosProfile' : 'MyERP::NewPosProfile') | abpLocalization }}
        </h5>
      </div>
      <div class="card-body">
        <form [formGroup]="form" (ngSubmit)="save()">
          <div class="row mb-3">
            <div class="col-md-4">
              <label class="form-label">{{ 'MyERP::ProfileName' | abpLocalization }} *</label>
              <input type="text" class="form-control" formControlName="profileName" [placeholder]="'::Placeholder:ProfileName' | abpLocalization" />
            </div>
            <div class="col-md-4">
              <label class="form-label">{{ 'MyERP::Warehouse' | abpLocalization }} *</label>
              <select class="form-select" formControlName="warehouseId">
                <option value="">—</option>
                @for (wh of warehouses(); track wh.id) {
                  <option [value]="wh.id">{{ wh.name }}</option>
                }
              </select>
            </div>
            <div class="col-md-4">
              <label class="form-label">{{ 'MyERP::Currency' | abpLocalization }}</label>
              <input type="text" class="form-control" formControlName="currencyCode" />
            </div>
          </div>

          <div class="row mb-3">
            <div class="col-md-4">
              <label class="form-label">{{ 'MyERP::InvoiceType' | abpLocalization }}</label>
              <select class="form-select" formControlName="invoiceType">
                <option value="POS Invoice">POS Invoice</option>
                <option value="Sales Invoice">Sales Invoice</option>
              </select>
              <small class="text-muted d-block mt-1">{{ 'MyERP::PosInvoiceTypeHelp' | abpLocalization }}</small>
            </div>
            <div class="col-md-4">
              <label class="form-label">{{ 'MyERP::WriteOffLimit' | abpLocalization }}</label>
              <input type="number" class="form-control" formControlName="writeOffLimit" step="0.01" />
            </div>
            <div class="col-md-4">
              <label class="form-label">{{ 'MyERP::Project' | abpLocalization }}</label>
              <select class="form-select" formControlName="projectId">
                <option value="">—</option>
                @for (p of projects(); track p.id) {
                  <option [value]="p.id">{{ p.projectName }}</option>
                }
              </select>
            </div>
            <div class="col-md-4">
              <label class="form-label">{{ 'MyERP::ReceiptEmailTemplate' | abpLocalization }}</label>
              <select class="form-select" formControlName="receiptEmailTemplateId">
                <option value="">—</option>
                @for (tpl of emailTemplates(); track tpl.id) {
                  <option [value]="tpl.id">{{ tpl.name }}</option>
                }
              </select>
              <small class="text-muted d-block mt-1">{{ 'MyERP::ReceiptEmailTemplateHelp' | abpLocalization }}</small>
            </div>
            <div class="col-md-4">
              <label class="form-label">{{ 'MyERP::DefaultCustomer' | abpLocalization }}</label>
              <app-link-picker
                formControlName="defaultCustomerId"
                [searchFn]="customerSearchFn"
                [getByIdFn]="customerGetByIdFn"
                [displayFn]="customerDisplayFn"
                [placeholder]="'::Placeholder:SearchCustomer' | abpLocalization" />
              <small class="text-muted d-block mt-1">{{ 'MyERP::PosDefaultCustomerHelp' | abpLocalization }}</small>
            </div>
          </div>

          <div class="row mb-3">
            <div class="col-md-6">
              <div class="form-check mt-2">
                <input type="checkbox" class="form-check-input" formControlName="validateStock" id="validateStock" />
                <label class="form-check-label" for="validateStock">{{ 'MyERP::ValidateStock' | abpLocalization }}</label>
              </div>
              <div class="form-check">
                <input type="checkbox" class="form-check-input" formControlName="postChangeGlEntries" id="postChange" />
                <label class="form-check-label" for="postChange">{{ 'MyERP::PostChangeGl' | abpLocalization }}</label>
              </div>
            </div>
          </div>

          <!-- Payment Methods -->
          <h6 class="mt-4 mb-2">{{ 'MyERP::PaymentModes' | abpLocalization }}</h6>
          <table class="table table-sm table-bordered">
            <thead class="table-light">
              <tr>
                <th>{{ 'MyERP::ModeOfPayment' | abpLocalization }}</th>
                <th>{{ 'MyERP::GLAccount' | abpLocalization }}</th>
                <th class="text-center">{{ 'MyERP::Default' | abpLocalization }}</th>
                <th style="width: 50px;"></th>
              </tr>
            </thead>
            <tbody formArrayName="paymentMethods">
              @for (pm of paymentMethods.controls; track pm) {
                <tr [formGroupName]="$index">
                  <td>
                    <select class="form-select form-select-sm" formControlName="modeOfPaymentId" (change)="onModeOfPaymentChange($index)">
                      <option value="">—</option>
                      @for (mop of modesOfPayment(); track mop.id) {
                        <option [value]="mop.id">{{ mop.name }}</option>
                      }
                    </select>
                  </td>
                  <td>
                    <select class="form-select form-select-sm" formControlName="accountId">
                      <option value="">—</option>
                      @for (acc of accounts(); track acc.id) {
                        <option [value]="acc.id">{{ acc.accountCode }} — {{ acc.accountName }}</option>
                      }
                    </select>
                  </td>
                  <td class="text-center">
                    <input type="checkbox" class="form-check-input" formControlName="isDefault" />
                  </td>
                  <td>
                    <button type="button" class="btn btn-sm btn-outline-danger" (click)="removePaymentMethod($index)">
                      <i class="bi bi-trash"></i>
                    </button>
                  </td>
                </tr>
              }
            </tbody>
          </table>
          <button type="button" class="btn btn-sm btn-outline-secondary mb-3" (click)="addPaymentMethod()">
            <i class="bi bi-plus-lg me-1"></i>{{ 'MyERP::AddRow' | abpLocalization }}
          </button>

          <!-- Applicable Users (ERPNext PR #58508) -->
          <h6 class="mt-4 mb-2">{{ 'MyERP::PosProfileUsers' | abpLocalization }}</h6>
          <table class="table table-sm table-bordered">
            <thead class="table-light">
              <tr>
                <th>{{ 'MyERP::User' | abpLocalization }}</th>
                <th class="text-center" style="width: 120px;">{{ 'MyERP::Default' | abpLocalization }}</th>
                <th style="width: 50px;"></th>
              </tr>
            </thead>
            <tbody formArrayName="users">
              @for (u of users.controls; track u) {
                <tr [formGroupName]="$index">
                  <td>
                    <select class="form-select form-select-sm" formControlName="userId">
                      <option value="">-- {{ 'MyERP::Select' | abpLocalization }} --</option>
                      @for (usr of availableUsers(); track usr.id) {
                        <option [value]="usr.id">{{ usr.userName }}@if (usr.email) { ({{ usr.email }}) }</option>
                      }
                    </select>
                  </td>
                  <td class="text-center">
                    <input type="checkbox" class="form-check-input" formControlName="isDefault" />
                  </td>
                  <td>
                    <button type="button" class="btn btn-sm btn-outline-danger" (click)="removeUser($index)">
                      <i class="bi bi-trash"></i>
                    </button>
                  </td>
                </tr>
              }
            </tbody>
          </table>
          <button type="button" class="btn btn-sm btn-outline-secondary mb-3" (click)="addUser()">
            <i class="bi bi-plus-lg me-1"></i>{{ 'MyERP::AddRow' | abpLocalization }}
          </button>

          <div class="d-flex justify-content-end gap-2 mt-4">
            <a routerLink=".." class="btn btn-secondary">{{ 'MyERP::Cancel' | abpLocalization }}</a>
            <button type="submit" class="btn btn-primary" [disabled]="!form.valid || saving">
              {{ 'MyERP::Save' | abpLocalization }}
            </button>
          </div>
        </form>
      </div>
    </div>
  `,
})
export class PosProfileFormComponent implements OnInit {
  private fb = inject(FormBuilder);
  private service = inject(PosProfileService);
  private customerService = inject(CustomerService, { optional: true });
  private warehouseService = inject(WarehouseService, { optional: true });
  private projectService = inject(ProjectService, { optional: true });
  private emailTemplateService = inject(EmailTemplateService, { optional: true });
  private modeOfPaymentService = inject(ModeOfPaymentService, { optional: true });
  private accountService = inject(AccountService, { optional: true });
  private router = inject(Router);
  private route = inject(ActivatedRoute);
  private companyContext = inject(CompanyContextService);
  private toaster = inject(ToasterService);
  private userLookupService = inject(IdentityUserLookupService, { optional: true });

  warehouses = signal<WarehouseDto[]>([]);
  projects = signal<ProjectDto[]>([]);
  emailTemplates = signal<EmailTemplateDto[]>([]);
  modesOfPayment = signal<ModeOfPaymentDto[]>([]);
  accounts = signal<AccountDto[]>([]);
  availableUsers = signal<UserData[]>([]);
  form!: FormGroup;
  saving = false;
  isEditMode = false;
  editId: string | null = null;
  private loadedProfile: PosProfileDto | null = null;

  customerSearchFn = (filter: string): Observable<CustomerDto[]> =>
    this.customerService?.getList({ filter, companyId: this.companyContext?.currentCompanyId?.() || undefined, skipCount: 0, maxResultCount: 20, sorting: '' } as any)
      .pipe(map(res => res.items ?? [])) ?? of([]);
  customerGetByIdFn = (id: string): Observable<CustomerDto | null> => this.customerService?.get(id) ?? of(null);
  customerDisplayFn = (c: CustomerDto | null) => c?.name ?? '';

  get paymentMethods(): FormArray {
    return this.form.get('paymentMethods') as FormArray;
  }

  get users(): FormArray {
    return this.form.get('users') as FormArray;
  }

  ngOnInit() {
    this.form = this.fb.group({
      profileName: ['', Validators.required],
      warehouseId: ['', Validators.required],
      currencyCode: [this.companyContext?.currentCurrency?.() || 'MYR'],
      invoiceType: ['POS Invoice'],
      validateStock: [true],
      writeOffLimit: [0],
      postChangeGlEntries: [false],
      projectId: [''],
      defaultCustomerId: [null as string | null],
      receiptEmailTemplateId: [''],
      paymentMethods: this.fb.array([]),
      users: this.fb.array([]),
    });

    const companyId = this.companyContext?.currentCompanyId?.() || undefined;
    const onLoadErr = (err: any) => this.toaster.error(
      extractAbpErrorMessage(err, '::FailedToLoadData'));
    this.warehouseService?.getList({ companyId, skipCount: 0, maxResultCount: 200, sorting: '' } as any).subscribe({
      next: res => this.warehouses.set(res.items ?? []),
      error: onLoadErr,
    });
    this.projectService?.getList({ companyId, skipCount: 0, maxResultCount: 200, sorting: '' } as any).subscribe({
      next: res => this.projects.set(res.items ?? []),
      error: onLoadErr,
    });
    this.emailTemplateService?.getList().subscribe({
      next: res => this.emailTemplates.set(res ?? []),
      error: onLoadErr,
    });
    this.modeOfPaymentService?.getList({ skipCount: 0, maxResultCount: 100, sorting: '' } as any).subscribe({
      next: res => this.modesOfPayment.set((res.items ?? []).filter(m => m.isActive !== false)),
      error: onLoadErr,
    });
    this.accountService?.getList({ companyId, skipCount: 0, maxResultCount: 500, sorting: 'accountCode asc' } as any).subscribe({
      next: res => this.accounts.set((res.items ?? []).filter(a => !a.isGroup)),
      error: onLoadErr,
    });
    this.userLookupService?.search({ filter: '', skipCount: 0, maxResultCount: 200, sorting: '' } as any).subscribe({
      next: res => this.availableUsers.set(res.items ?? []),
      error: onLoadErr,
    });

    this.editId = this.route.snapshot.paramMap.get('id');
    if (this.editId) {
      this.isEditMode = true;
      this.service.get(this.editId).subscribe({
        next: (p) => {
          this.loadedProfile = p;
          this.form.patchValue({
            profileName: p.profileName,
            warehouseId: p.warehouseId,
            currencyCode: p.currencyCode,
            invoiceType: p.invoiceType,
            validateStock: p.validateStock,
            writeOffLimit: p.writeOffLimit,
            postChangeGlEntries: p.postChangeGlEntries,
            projectId: p.projectId ?? '',
            defaultCustomerId: p.defaultCustomerId ?? null,
            receiptEmailTemplateId: p.receiptEmailTemplateId ?? '',
          });
          (p.paymentMethods ?? []).forEach(pm => this.addPaymentMethod(pm));
          (p.users ?? []).forEach(u => this.addUser(u));
        },
      });
    } else {
      this.addPaymentMethod(); // Start with one empty row
    }
  }

  onModeOfPaymentChange(idx: number) {
    const row = this.paymentMethods.at(idx);
    const mopId = row?.get('modeOfPaymentId')?.value;
    const mop = this.modesOfPayment().find(m => m.id === mopId);
    if (mop?.defaultAccountId && !row.get('accountId')?.value) {
      row.patchValue({ accountId: mop.defaultAccountId });
    }
  }

  addPaymentMethod(data?: any) {
    this.paymentMethods.push(this.fb.group({
      modeOfPaymentId: [data?.modeOfPaymentId || '', Validators.required],
      accountId: [data?.accountId || '', Validators.required],
      isDefault: [data?.isDefault || false],
    }));
  }

  removePaymentMethod(idx: number) {
    this.paymentMethods.removeAt(idx);
  }

  addUser(data?: any) {
    this.users.push(this.fb.group({
      userId: [data?.userId || '', Validators.required],
      isDefault: [data?.isDefault || false],
    }));
  }

  removeUser(idx: number) {
    this.users.removeAt(idx);
  }

  /** Update replaces the whole profile, so settings this form does not show must be sent back unchanged. */
  private getSettingsNotOnForm() {
    const p = this.loadedProfile;
    if (!p) return {};
    return {
      priceListId: p.priceListId,
      isDisabled: p.isDisabled,
      hideUnavailableItems: p.hideUnavailableItems,
      taxTemplateId: p.taxTemplateId,
      writeOffAccountId: p.writeOffAccountId,
      writeOffCostCenterId: p.writeOffCostCenterId,
      incomeAccountId: p.incomeAccountId,
      expenseAccountId: p.expenseAccountId,
      itemGroupIds: (p.itemGroups ?? []).map(g => g.itemGroupId),
      customerGroupIds: (p.customerGroups ?? []).map(g => g.customerGroupId),
    };
  }

  save() {
    if (!this.form.valid) return;
    this.saving = true;

    const payload = {
      ...this.getSettingsNotOnForm(),
      ...this.form.value,
      companyId: this.companyContext.currentCompanyId(),
    };

    const action$ = this.isEditMode
      ? this.service.update(this.editId!, payload)
      : this.service.create(payload);

    action$.subscribe({
      next: () => {
        this.toaster.success('MyERP::SuccessfullySaved');
        this.router.navigate(['..'], { relativeTo: this.route });
      },
      error: (err) => { this.saving = false; this.toaster.error(extractAbpErrorMessage(err, '::FailedToSavePosProfile')); },
    });
  }
}
