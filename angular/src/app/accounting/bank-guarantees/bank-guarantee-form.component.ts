import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { FormBuilder, FormGroup, ReactiveFormsModule, Validators } from '@angular/forms';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { BankGuaranteeService } from '../../proxy/accounting/bank-guarantee.service';
import { BankAccountService } from '../../proxy/accounting/bank-account.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { SupplierService } from '../../proxy/purchasing/supplier.service';
import { SalesOrderService } from '../../proxy/sales/sales-order.service';
import { PurchaseOrderService } from '../../proxy/purchasing/purchase-order.service';
import { ProjectService } from '../../proxy/projects/project.service';
import { BankGuaranteeType } from '../../proxy/accounting/bank-guarantee-type.enum';
import type { BankAccountDto } from '../../proxy/accounting/models';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { todayLocalDate } from '../../shared/utils/date-defaults.util';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-bank-guarantee-form',
  standalone: true,
  imports: [CommonModule, RouterModule, ReactiveFormsModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <div class="card">
      <div class="card-header d-flex justify-content-between align-items-center">
        <h5 class="mb-0">
          <i class="bi bi-shield-check me-2"></i>
          {{ (isEditMode ? '::EditBankGuarantee' : '::NewBankGuarantee') | abpLocalization }}
        </h5>
        <a [routerLink]="isEditMode && id ? ['/accounting/bank-guarantees', id] : ['/accounting/bank-guarantees']"
           class="btn btn-outline-secondary btn-sm">
          <i class="fas fa-arrow-left me-1"></i>{{ '::Back' | abpLocalization }}
        </a>
      </div>
      <div class="card-body">
        <form [formGroup]="form" (ngSubmit)="save()">
          <!-- Guarantee Type, Reference Order & Party -->
          <div class="row g-3 mb-3">
            <div class="col-md-4">
              <label class="form-label">{{ '::BankGuaranteeType' | abpLocalization }} *</label>
              <select class="form-select" formControlName="bgType" (change)="onBgTypeChange()">
                <option [ngValue]="BankGuaranteeType.Receiving">{{ '::Receiving' | abpLocalization }} (Customer / SO)</option>
                <option [ngValue]="BankGuaranteeType.Providing">{{ '::Providing' | abpLocalization }} (Supplier / PO)</option>
              </select>
            </div>
            <div class="col-md-4">
              <label class="form-label">{{ '::ReferenceOrder' | abpLocalization }}</label>
              <select class="form-select" formControlName="referenceDocId" (change)="onReferenceOrderChange()">
                <option value="">—</option>
                @for (ord of referenceOrderOptions(); track ord.id) {
                  <option [value]="ord.id">{{ ord.label }}{{ ord.partyName ? (' — ' + ord.partyName) : '' }}</option>
                }
              </select>
            </div>
            @if (isReceiving()) {
              <div class="col-md-4">
                <label class="form-label">{{ '::Customer' | abpLocalization }} *</label>
                <select class="form-select" formControlName="customerId" (change)="onCustomerChange()">
                  <option value="">-- {{ '::Select' | abpLocalization }} --</option>
                  @for (c of customers(); track c.id) {
                    <option [value]="c.id">{{ c.name }}</option>
                  }
                </select>
              </div>
            } @else {
              <div class="col-md-4">
                <label class="form-label">{{ '::Supplier' | abpLocalization }} *</label>
                <select class="form-select" formControlName="supplierId" (change)="onSupplierChange()">
                  <option value="">-- {{ '::Select' | abpLocalization }} --</option>
                  @for (s of suppliers(); track s.id) {
                    <option [value]="s.id">{{ s.name }}</option>
                  }
                </select>
              </div>
            }
          </div>

          <!-- Guarantee Identity & Project -->
          <div class="row g-3 mb-3">
            <div class="col-md-4">
              <label class="form-label">{{ '::BankGuaranteeNumber' | abpLocalization }} *</label>
              <input type="text" class="form-control" formControlName="bankGuaranteeNumber" />
            </div>
            <div class="col-md-4">
              <label class="form-label">{{ '::NameOfBeneficiary' | abpLocalization }} *</label>
              <input type="text" class="form-control" formControlName="nameOfBeneficiary" />
            </div>
            <div class="col-md-4">
              <label class="form-label">{{ '::Project' | abpLocalization }}</label>
              <select class="form-select" formControlName="projectId" (change)="onProjectChange()">
                <option value="">—</option>
                @for (p of projects(); track p.id) {
                  <option [value]="p.id">{{ p.name }}</option>
                }
              </select>
            </div>
          </div>

          <!-- Financial & Dates -->
          <div class="row g-3 mb-3">
            <div class="col-md-3">
              <label class="form-label">{{ '::Amount' | abpLocalization }} *</label>
              <input type="number" step="0.01" min="0.01" class="form-control" formControlName="amount" />
            </div>
            <div class="col-md-3">
              <label class="form-label">{{ '::StartDate' | abpLocalization }} *</label>
              <input type="date" class="form-control" formControlName="startDate" />
            </div>
            <div class="col-md-3">
              <label class="form-label">{{ '::ValidityInDays' | abpLocalization }}</label>
              <input type="number" min="0" class="form-control" formControlName="validityDays" />
            </div>
            <div class="col-md-3">
              <label class="form-label">{{ '::EndDate' | abpLocalization }}</label>
              <input type="text" class="form-control bg-light" [value]="computedEndDate()" readonly />
            </div>
          </div>

          <!-- Bank Account Info -->
          <h6 class="border-bottom pb-2 mt-4 mb-3 text-muted">
            <i class="bi bi-bank me-2"></i>{{ '::BankAccountInfo' | abpLocalization }}
          </h6>
          <div class="row g-3 mb-3">
            <div class="col-md-4">
              <label class="form-label">{{ '::BankAccount' | abpLocalization }}</label>
              <select class="form-select" formControlName="bankAccountId" (change)="onBankAccountChange()">
                <option value="">—</option>
                @for (ba of bankAccounts(); track ba.id) {
                  <option [value]="ba.id">{{ ba.accountName }}{{ ba.bankName ? (' (' + ba.bankName + ')') : '' }}</option>
                }
              </select>
            </div>
            <div class="col-md-4">
              <label class="form-label">{{ '::Bank' | abpLocalization }} *</label>
              <input type="text" class="form-control" formControlName="bank" />
            </div>
            <div class="col-md-4">
              <label class="form-label">{{ '::BankAccountNo' | abpLocalization }}</label>
              <input type="text" class="form-control" formControlName="bankAccountNumber" />
            </div>
          </div>

          <div class="row g-3 mb-3">
            <div class="col-md-3">
              <label class="form-label">{{ '::Iban' | abpLocalization }}</label>
              <input type="text" class="form-control" formControlName="iban" />
            </div>
            <div class="col-md-3">
              <label class="form-label">{{ '::BranchCode' | abpLocalization }}</label>
              <input type="text" class="form-control" formControlName="branchCode" />
            </div>
            <div class="col-md-3">
              <label class="form-label">{{ '::SwiftNumber' | abpLocalization }}</label>
              <input type="text" class="form-control" formControlName="swiftNumber" />
            </div>
            <div class="col-md-3">
              <label class="form-label">{{ '::FixedDepositNumber' | abpLocalization }}</label>
              <input type="text" class="form-control" formControlName="fixedDepositNumber" />
            </div>
          </div>

          <!-- Additional Info -->
          <h6 class="border-bottom pb-2 mt-4 mb-3 text-muted">
            <i class="bi bi-info-circle me-2"></i>{{ '::OtherDetails' | abpLocalization }}
          </h6>
          <div class="row g-3 mb-3">
            <div class="col-md-6">
              <label class="form-label">{{ '::MarginMoney' | abpLocalization }}</label>
              <input type="number" step="0.01" min="0" class="form-control" formControlName="marginMoney" />
            </div>
            <div class="col-md-6">
              <label class="form-label">{{ '::ChargesIncurred' | abpLocalization }}</label>
              <input type="number" step="0.01" min="0" class="form-control" formControlName="charges" />
            </div>
          </div>

          <div class="row mb-3">
            <div class="col-12">
              <label class="form-label">{{ '::ClausesAndConditions' | abpLocalization }}</label>
              <textarea class="form-control" rows="3" formControlName="clausesAndConditions"></textarea>
            </div>
          </div>

          <div class="d-flex justify-content-end gap-2 mt-4">
            <a [routerLink]="['/accounting/bank-guarantees']" class="btn btn-secondary btn-sm">
              {{ '::Cancel' | abpLocalization }}
            </a>
            <button type="submit" class="btn btn-primary btn-sm" [disabled]="form.invalid || !hasValidParty() || isSaving">
              @if (isSaving) {
                <span class="spinner-border spinner-border-sm me-1" role="status" aria-hidden="true"></span>
              }
              {{ '::Save' | abpLocalization }}
            </button>
          </div>
        </form>
      </div>
    </div>
  `
})
export class BankGuaranteeFormComponent implements OnInit {
  private readonly fb = inject(FormBuilder);
  private readonly router = inject(Router);
  private readonly route = inject(ActivatedRoute);
  private readonly service = inject(BankGuaranteeService);
  private readonly bankAccountService = inject(BankAccountService, { optional: true });
  private readonly customerService = inject(CustomerService, { optional: true });
  private readonly supplierService = inject(SupplierService, { optional: true });
  private readonly salesOrderService = inject(SalesOrderService, { optional: true });
  private readonly purchaseOrderService = inject(PurchaseOrderService, { optional: true });
  private readonly projectService = inject(ProjectService, { optional: true });
  private readonly companyContext = inject(CompanyContextService);
  private readonly toaster = inject(ToasterService);

  protected readonly BankGuaranteeType = BankGuaranteeType;

  id?: string;
  isEditMode = false;
  isSaving = false;

  customers = signal<{ id: string; name: string }[]>([]);
  suppliers = signal<{ id: string; name: string }[]>([]);
  salesOrders = signal<{ id: string; label: string; partyName?: string }[]>([]);
  purchaseOrders = signal<{ id: string; label: string; partyName?: string }[]>([]);
  projects = signal<{ id: string; name: string }[]>([]);
  bankAccounts = signal<BankAccountDto[]>([]);

  form: FormGroup = this.fb.group({
    companyId: ['', Validators.required],
    bgType: [BankGuaranteeType.Receiving, Validators.required],
    referenceDocType: [''],
    referenceDocId: [''],
    referenceDocName: [''],
    customerId: [''],
    customerName: [''],
    supplierId: [''],
    supplierName: [''],
    projectId: [''],
    projectName: [''],
    bankGuaranteeNumber: ['', Validators.required],
    nameOfBeneficiary: ['', Validators.required],
    amount: [0, [Validators.required, Validators.min(0.01)]],
    startDate: [todayLocalDate(), Validators.required],
    validityDays: [90, Validators.min(0)],
    bankAccountId: [''],
    bank: ['', Validators.required],
    bankAccountNumber: [''],
    iban: [''],
    branchCode: [''],
    swiftNumber: [''],
    fixedDepositNumber: [''],
    marginMoney: [0, Validators.min(0)],
    charges: [0, Validators.min(0)],
    clausesAndConditions: [''],
  });

  isReceiving(): boolean {
    return Number(this.form.get('bgType')?.value) === BankGuaranteeType.Receiving;
  }

  hasValidParty(): boolean {
    return this.isReceiving()
      ? !!this.form.get('customerId')?.value
      : !!this.form.get('supplierId')?.value;
  }

  referenceOrderOptions(): { id: string; label: string; partyName?: string }[] {
    return this.isReceiving() ? this.salesOrders() : this.purchaseOrders();
  }

  computedEndDate(): string {
    const start = this.form.get('startDate')?.value;
    const days = Number(this.form.get('validityDays')?.value ?? 0);
    if (!start || days <= 0) return '—';
    const d = new Date(start);
    if (isNaN(d.getTime())) return '—';
    d.setDate(d.getDate() + days);
    return d.toISOString().substring(0, 10);
  }

  ngOnInit(): void {
    this.id = this.route.snapshot.params['id'];
    this.isEditMode = !!this.id;

    const currentCompanyId = this.companyContext.currentCompanyId() || '';
    if (currentCompanyId) {
      this.form.patchValue({ companyId: currentCompanyId });
    }

    this.loadLookups(currentCompanyId);

    if (this.isEditMode && this.id) {
      this.service.get(this.id).subscribe({
        next: (bg) => {
          this.form.patchValue({
            companyId: bg.companyId,
            bgType: bg.bgType,
            referenceDocType: bg.referenceDocType ?? '',
            referenceDocId: bg.referenceDocId ?? '',
            referenceDocName: bg.referenceDocName ?? '',
            customerId: bg.customerId ?? '',
            customerName: bg.customerName ?? '',
            supplierId: bg.supplierId ?? '',
            supplierName: bg.supplierName ?? '',
            projectId: bg.projectId ?? '',
            projectName: bg.projectName ?? '',
            bankGuaranteeNumber: bg.bankGuaranteeNumber ?? '',
            nameOfBeneficiary: bg.nameOfBeneficiary ?? '',
            amount: bg.amount ?? 0,
            startDate: bg.startDate ? bg.startDate.substring(0, 10) : '',
            validityDays: bg.validityDays ?? 0,
            bankAccountId: bg.bankAccountId ?? '',
            bank: bg.bank ?? '',
            bankAccountNumber: bg.bankAccountNumber ?? '',
            iban: bg.iban ?? '',
            branchCode: bg.branchCode ?? '',
            swiftNumber: bg.swiftNumber ?? '',
            fixedDepositNumber: bg.fixedDepositNumber ?? '',
            marginMoney: bg.marginMoney ?? 0,
            charges: bg.charges ?? 0,
            clausesAndConditions: bg.clausesAndConditions ?? '',
          });
        },
        error: err => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
    }
  }

  private loadLookups(companyId: string): void {
    const cid = companyId || undefined;
    this.customerService?.getList({ companyId: cid, maxResultCount: 500 } as any).subscribe(r =>
      this.customers.set((r.items ?? []).map((c: any) => ({ id: c.id, name: c.name ?? c.customerName }))));
    this.supplierService?.getList({ companyId: cid, maxResultCount: 500 } as any).subscribe(r =>
      this.suppliers.set((r.items ?? []).map((s: any) => ({ id: s.id, name: s.name ?? s.supplierName }))));
    this.salesOrderService?.getList({ companyId: cid, maxResultCount: 200 }).subscribe(r =>
      this.salesOrders.set((r.items ?? []).filter(o => o.status !== 'Cancelled').map(o => ({
        id: o.id!, label: o.orderNumber || o.id!, partyName: o.customerName ?? undefined,
      }))));
    this.purchaseOrderService?.getList({ companyId: cid, maxResultCount: 200 }).subscribe(r =>
      this.purchaseOrders.set((r.items ?? []).filter(o => o.status !== 'Cancelled').map(o => ({
        id: o.id!, label: o.orderNumber || o.id!, partyName: o.supplierName ?? undefined,
      }))));
    this.projectService?.getList({ companyId: cid, maxResultCount: 200 }).subscribe(r =>
      this.projects.set((r.items ?? []).map((p: any) => ({ id: p.id, name: p.projectName ?? p.name }))));
    this.bankAccountService?.getList({ companyId: cid, maxResultCount: 200 }).subscribe(r =>
      this.bankAccounts.set((r.items ?? []).filter(b => !b.isDisabled)));
  }

  onBgTypeChange(): void {
    this.form.patchValue({
      referenceDocType: '',
      referenceDocId: '',
      referenceDocName: '',
      customerId: '',
      customerName: '',
      supplierId: '',
      supplierName: '',
    });
  }

  onReferenceOrderChange(): void {
    const refId = this.form.get('referenceDocId')?.value;
    const bgType = Number(this.form.get('bgType')?.value) as BankGuaranteeType;
    if (!refId) {
      this.form.patchValue({ referenceDocType: '', referenceDocName: '' });
      return;
    }

    this.service.getVoucherDetails(bgType, refId).subscribe({
      next: defs => {
        this.form.patchValue({
          companyId: defs.companyId || this.form.get('companyId')?.value,
          referenceDocType: defs.referenceDocType || '',
          referenceDocName: defs.referenceDocName || '',
          amount: defs.amount || this.form.get('amount')?.value,
          customerId: defs.customerId || '',
          customerName: defs.customerName || '',
          supplierId: defs.supplierId || '',
          supplierName: defs.supplierName || '',
          projectId: defs.projectId || this.form.get('projectId')?.value,
          projectName: defs.projectName || this.form.get('projectName')?.value,
          nameOfBeneficiary: this.form.get('nameOfBeneficiary')?.value || defs.suggestedBeneficiaryName || '',
        });
      },
      error: err => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  onCustomerChange(): void {
    const id = this.form.get('customerId')?.value;
    const found = this.customers().find(c => c.id === id);
    this.form.patchValue({ customerName: found?.name ?? '', supplierId: '', supplierName: '' });
  }

  onSupplierChange(): void {
    const id = this.form.get('supplierId')?.value;
    const found = this.suppliers().find(s => s.id === id);
    this.form.patchValue({ supplierName: found?.name ?? '', customerId: '', customerName: '' });
    if (found?.name && !this.form.get('nameOfBeneficiary')?.value) {
      this.form.patchValue({ nameOfBeneficiary: found.name });
    }
  }

  onProjectChange(): void {
    const id = this.form.get('projectId')?.value;
    const found = this.projects().find(p => p.id === id);
    this.form.patchValue({ projectName: found?.name ?? '' });
  }

  onBankAccountChange(): void {
    const id = this.form.get('bankAccountId')?.value;
    const ba = this.bankAccounts().find(b => b.id === id);
    if (!ba) return;
    this.form.patchValue({
      bank: ba.bankName || this.form.get('bank')?.value,
      bankAccountNumber: ba.bankAccountNo || '',
      iban: ba.iban || '',
      branchCode: ba.branchCode || '',
      swiftNumber: ba.swiftCode || '',
    });
  }

  save(): void {
    if (this.form.invalid || !this.hasValidParty()) return;

    this.isSaving = true;
    const raw = this.form.value;
    const receiving = Number(raw.bgType) === BankGuaranteeType.Receiving;
    const payload = {
      companyId: raw.companyId || this.companyContext.currentCompanyId(),
      bgType: Number(raw.bgType) as BankGuaranteeType,
      referenceDocType: raw.referenceDocId ? (receiving ? 'SalesOrder' : 'PurchaseOrder') : null,
      referenceDocId: raw.referenceDocId || null,
      referenceDocName: raw.referenceDocName || null,
      customerId: receiving ? (raw.customerId || null) : null,
      customerName: receiving ? (raw.customerName || null) : null,
      supplierId: !receiving ? (raw.supplierId || null) : null,
      supplierName: !receiving ? (raw.supplierName || null) : null,
      projectId: raw.projectId || null,
      projectName: raw.projectName || null,
      amount: Number(raw.amount),
      startDate: raw.startDate,
      validityDays: Number(raw.validityDays ?? 0),
      bankAccountId: raw.bankAccountId || null,
      bank: raw.bank || null,
      bankAccountNumber: raw.bankAccountNumber || null,
      iban: raw.iban || null,
      branchCode: raw.branchCode || null,
      swiftNumber: raw.swiftNumber || null,
      bankGuaranteeNumber: raw.bankGuaranteeNumber || null,
      nameOfBeneficiary: raw.nameOfBeneficiary || null,
      marginMoney: Number(raw.marginMoney ?? 0),
      charges: Number(raw.charges ?? 0),
      fixedDepositNumber: raw.fixedDepositNumber || null,
      clausesAndConditions: raw.clausesAndConditions || null,
    };

    const request$ = this.isEditMode && this.id
      ? this.service.update(this.id, payload)
      : this.service.create(payload);

    request$.subscribe({
      next: (saved) => {
        this.isSaving = false;
        this.toaster.success('::SuccessfullySaved');
        this.router.navigate(['/accounting/bank-guarantees', saved.id]);
      },
      error: (err: any) => {
        this.isSaving = false;
        this.toaster.error(extractAbpErrorMessage(err, '::SaveFailed'));
      }
    });
  }
}
