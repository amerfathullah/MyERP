import { Component, inject, OnInit, signal, computed, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormBuilder, FormGroup, ReactiveFormsModule, Validators } from '@angular/forms';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { LocalizationPipe, LocalizationService } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { BreadcrumbComponent } from '../../shared/components/breadcrumb/breadcrumb.component';
import { PaymentRequestService } from '../../proxy/accounting/payment-request.service';
import { BankAccountService } from '../../proxy/accounting/bank-account.service';
import { SalesInvoiceService } from '../../proxy/sales/sales-invoice.service';
import { SalesOrderService } from '../../proxy/sales/sales-order.service';
import { PurchaseInvoiceService } from '../../proxy/purchasing/purchase-invoice.service';
import { PurchaseOrderService } from '../../proxy/purchasing/purchase-order.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import type {
  BankAccountDto,
  CreatePaymentRequestDto,
  PaymentRequestDto,
  PaymentRequestReferenceDefaultsDto,
  UpdatePaymentRequestDto,
} from '../../proxy/accounting/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

export interface ReferenceDocumentOption {
  id: string;
  label: string;
  partyName?: string;
  amount?: number;
  currency?: string;
}

@Component({
  selector: 'app-payment-request-form',
  standalone: true,
  imports: [CommonModule, ReactiveFormsModule, RouterLink, LocalizationPipe, BreadcrumbComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <app-breadcrumb />
    <div class="container-fluid my-3">
      <div class="card">
        <div class="card-header d-flex justify-content-between align-items-center">
          <h5 class="mb-0">
            <i class="fas fa-credit-card me-2"></i>
            {{ (isEditMode() ? '::EditPaymentRequest' : '::NewPaymentRequest') | abpLocalization }}
          </h5>
          <a class="btn btn-outline-secondary btn-sm"
             [routerLink]="isEditMode() ? ['/accounting/payment-requests', editId()] : ['/accounting/payment-requests']">
            <i class="fas fa-arrow-left me-1"></i>{{ '::Back' | abpLocalization }}
          </a>
        </div>
        <div class="card-body">
          @if (loading()) {
            <div class="text-center py-4">
              <div class="spinner-border text-primary" role="status"></div>
            </div>
          } @else {
            <form [formGroup]="form" (ngSubmit)="save()">
              <!-- Reference Section -->
              <h6 class="text-muted text-uppercase small fw-bold mb-3">{{ '::ReferenceDocument' | abpLocalization }}</h6>
              <div class="row g-3 mb-4">
                <div class="col-md-4">
                  <label class="form-label">{{ '::ReferenceDoctype' | abpLocalization }} *</label>
                  <select class="form-select" formControlName="referenceDoctype" (change)="onDoctypeChange()">
                    <option value="SalesInvoice">Sales Invoice (Inward)</option>
                    <option value="SalesOrder">Sales Order (Inward)</option>
                    <option value="PurchaseInvoice">Purchase Invoice (Outward)</option>
                    <option value="PurchaseOrder">Purchase Order (Outward)</option>
                  </select>
                </div>
                <div class="col-md-5">
                  <label class="form-label">{{ '::ReferenceDocument' | abpLocalization }} *</label>
                  @if (isEditMode()) {
                    <input class="form-control" [value]="referenceDisplay()" readonly />
                  } @else {
                    <select class="form-select" formControlName="referenceId" (change)="onReferenceSelected()">
                      <option value="">{{ '::SelectReferenceDocument' | abpLocalization }}</option>
                      @for (doc of referenceOptions(); track doc.id) {
                        <option [value]="doc.id">
                          {{ doc.label }}{{ doc.partyName ? (' — ' + doc.partyName) : '' }}{{ doc.amount !== undefined ? (' (' + (doc.currency || 'MYR') + ' ' + (doc.amount | number:'1.2-2') + ')') : '' }}
                        </option>
                      }
                    </select>
                  }
                </div>
                <div class="col-md-3">
                  <label class="form-label">{{ '::PaymentType' | abpLocalization }}</label>
                  <input class="form-control" [value]="paymentRequestType()" readonly />
                </div>
              </div>

              @if (referenceDefaults(); as defs) {
                <div class="alert alert-info py-2 px-3 mb-4 d-flex flex-wrap gap-4 align-items-center small">
                  <div>
                    <span class="text-muted">{{ '::ReferenceTotal' | abpLocalization }}:</span>
                    <strong class="ms-1">{{ defs.currency || 'MYR' }} {{ defs.referenceGrandTotal | number:'1.2-2' }}</strong>
                  </div>
                  <div>
                    <span class="text-muted">{{ '::AlreadyRequested' | abpLocalization }}:</span>
                    <strong class="ms-1">{{ defs.currency || 'MYR' }} {{ defs.existingRequestedAmount | number:'1.2-2' }}</strong>
                  </div>
                  <div>
                    <span class="text-muted">{{ '::RemainingRequestableAmount' | abpLocalization }}:</span>
                    <strong class="ms-1" [class.text-success]="(defs.remainingRequestableAmount ?? 0) > 0" [class.text-danger]="(defs.remainingRequestableAmount ?? 0) <= 0">
                      {{ defs.currency || 'MYR' }} {{ defs.remainingRequestableAmount | number:'1.2-2' }}
                    </strong>
                  </div>
                </div>
              }

              <!-- Party & Amount Section -->
              <h6 class="text-muted text-uppercase small fw-bold mb-3">{{ '::Party' | abpLocalization }} &amp; {{ '::Amount' | abpLocalization }}</h6>
              <div class="row g-3 mb-4">
                <div class="col-md-3">
                  <label class="form-label">{{ '::PartyType' | abpLocalization }}</label>
                  <input class="form-control" formControlName="partyType" readonly />
                </div>
                <div class="col-md-4">
                  <label class="form-label">{{ '::Party' | abpLocalization }}</label>
                  <input class="form-control" formControlName="partyName" readonly />
                </div>
                <div class="col-md-3">
                  <label class="form-label">{{ '::Amount' | abpLocalization }} *</label>
                  <input type="number" step="0.01" min="0.01" class="form-control" formControlName="grandTotal" />
                </div>
                <div class="col-md-2">
                  <label class="form-label">{{ '::Currency' | abpLocalization }} *</label>
                  <input class="form-control" formControlName="currency" />
                </div>
              </div>

              <!-- Payment Route Section -->
              <h6 class="text-muted text-uppercase small fw-bold mb-2">{{ '::PaymentRoute' | abpLocalization }}</h6>
              @if (!isOutward()) {
                <p class="text-muted small mb-3">{{ '::PaymentRouteHint' | abpLocalization }}</p>
              }
              <div class="row g-3 mb-4">
                <div class="col-md-4">
                  <label class="form-label">{{ '::BankAccount' | abpLocalization }}</label>
                  <select class="form-select" formControlName="bankAccountId" (change)="onBankAccountChange()">
                    <option value="">—</option>
                    @for (ba of filteredBankAccounts(); track ba.id) {
                      <option [value]="ba.id">
                        {{ ba.accountName }}{{ ba.bankName ? (' (' + ba.bankName + ')') : '' }}
                      </option>
                    }
                  </select>
                </div>
                @if (!isOutward()) {
                  <div class="col-md-4">
                    <label class="form-label">{{ '::PaymentGateway' | abpLocalization }}</label>
                    <input class="form-control" formControlName="paymentGateway" (input)="onGatewayChange()" placeholder="e.g. Stripe, FPX, Billplz" />
                  </div>
                  <div class="col-md-4">
                    <label class="form-label">{{ '::PaymentUrl' | abpLocalization }}</label>
                    <input class="form-control" formControlName="paymentUrl" placeholder="https://..." />
                  </div>
                }
              </div>

              <!-- Email Notification Section -->
              <h6 class="text-muted text-uppercase small fw-bold mb-3">{{ '::Email' | abpLocalization }}</h6>
              <div class="row g-3 mb-4">
                <div class="col-md-4">
                  <label class="form-label">{{ '::EmailTo' | abpLocalization }}</label>
                  <input type="email" multiple class="form-control" formControlName="emailTo" />
                </div>
                <div class="col-md-8">
                  <label class="form-label">{{ '::Subject' | abpLocalization }}</label>
                  <input class="form-control" formControlName="subject" />
                </div>
                <div class="col-12">
                  <label class="form-label">{{ '::Message' | abpLocalization }}</label>
                  <textarea rows="3" class="form-control" formControlName="message"></textarea>
                </div>
                @if (!isOutward()) {
                  <div class="col-12">
                    <div class="form-check">
                      <input type="checkbox" class="form-check-input" id="muteEmail" formControlName="muteEmail" />
                      <label class="form-check-label" for="muteEmail">{{ '::MuteEmail' | abpLocalization }}</label>
                    </div>
                  </div>
                }
              </div>

              <div class="d-flex justify-content-end gap-2">
                <a class="btn btn-outline-secondary"
                   [routerLink]="isEditMode() ? ['/accounting/payment-requests', editId()] : ['/accounting/payment-requests']">
                  {{ '::Cancel' | abpLocalization }}
                </a>
                <button type="submit" class="btn btn-primary" [disabled]="saving() || form.invalid">
                  @if (saving()) {
                    <span class="spinner-border spinner-border-sm me-1"></span>
                  }
                  <i class="fas fa-save me-1"></i>{{ '::Save' | abpLocalization }}
                </button>
              </div>
            </form>
          }
        </div>
      </div>
    </div>
  `,
})
export class PaymentRequestFormComponent implements OnInit {
  private fb = inject(FormBuilder);
  private route = inject(ActivatedRoute);
  private router = inject(Router);
  private service = inject(PaymentRequestService);
  private bankAccountService = inject(BankAccountService, { optional: true });
  private salesInvoiceService = inject(SalesInvoiceService, { optional: true });
  private salesOrderService = inject(SalesOrderService, { optional: true });
  private purchaseInvoiceService = inject(PurchaseInvoiceService, { optional: true });
  private purchaseOrderService = inject(PurchaseOrderService, { optional: true });
  private companyContext = inject(CompanyContextService, { optional: true });
  private toaster = inject(ToasterService);
  private l = inject(LocalizationService);

  editId = signal<string | null>(null);
  isEditMode = computed(() => !!this.editId());
  loading = signal(false);
  saving = signal(false);
  referenceOptions = signal<ReferenceDocumentOption[]>([]);
  bankAccounts = signal<BankAccountDto[]>([]);
  referenceDefaults = signal<PaymentRequestReferenceDefaultsDto | null>(null);
  referenceDisplay = signal('');

  form: FormGroup = this.fb.group({
    companyId: [''],
    referenceDoctype: ['SalesInvoice', Validators.required],
    referenceId: ['', Validators.required],
    partyType: ['Customer'],
    partyId: [''],
    partyName: [''],
    grandTotal: [null, [Validators.required, Validators.min(0.01)]],
    currency: ['MYR', Validators.required],
    bankAccountId: [''],
    paymentGateway: [''],
    paymentUrl: [''],
    emailTo: [''],
    subject: [''],
    message: [''],
    muteEmail: [false],
    isASubscription: [false],
    subscriptionId: [null],
  });

  paymentRequestType(): string {
    const dt = this.form.get('referenceDoctype')?.value;
    return dt === 'PurchaseInvoice' || dt === 'PurchaseOrder' ? 'Outward' : 'Inward';
  }

  isOutward(): boolean {
    return this.paymentRequestType() === 'Outward';
  }

  filteredBankAccounts = computed(() => {
    const all = this.bankAccounts().filter(b => !b.isDisabled);
    const outward = this.isOutward();
    const partyId = this.form.get('partyId')?.value;
    if (outward) {
      return all.filter(b => !b.isCompanyAccount && (!partyId || b.partyId === partyId));
    }
    return all.filter(b => b.isCompanyAccount);
  });

  ngOnInit(): void {
    const id = this.route.snapshot.paramMap.get('id');
    const companyId = this.companyContext?.currentCompanyId() || '';
    this.form.patchValue({ companyId });
    this.loadBankAccounts(companyId);

    if (id) {
      this.editId.set(id);
      this.loadExisting(id);
      return;
    }

    const qDoctype = this.route.snapshot.queryParamMap?.get('referenceDoctype');
    const qRefId = this.route.snapshot.queryParamMap?.get('referenceId');
    if (qDoctype) {
      this.form.patchValue({ referenceDoctype: qDoctype });
    }
    this.loadReferenceDocuments(this.form.get('referenceDoctype')?.value || 'SalesInvoice', qRefId || undefined);
    if (qDoctype && qRefId) {
      this.form.patchValue({ referenceId: qRefId });
      this.fetchReferenceDefaults(qDoctype, qRefId);
    }
  }

  private loadExisting(id: string): void {
    this.loading.set(true);
    this.service.get(id).subscribe({
      next: (pr: PaymentRequestDto) => {
        this.loading.set(false);
        this.referenceDisplay.set(
          pr.referenceNumber ? `${pr.referenceNumber} (${pr.referenceDoctype})` : (pr.referenceDoctype || '')
        );
        this.form.patchValue({
          companyId: pr.companyId || '',
          referenceDoctype: pr.referenceDoctype || 'SalesInvoice',
          referenceId: pr.referenceId || '',
          partyType: pr.partyType || 'Customer',
          partyId: pr.partyId || '',
          partyName: pr.partyName || '',
          grandTotal: pr.grandTotal ?? null,
          currency: pr.currency || 'MYR',
          bankAccountId: pr.bankAccountId || '',
          paymentGateway: pr.paymentGateway || '',
          paymentUrl: pr.paymentUrl || '',
          emailTo: pr.emailTo || '',
          subject: pr.subject || '',
          message: pr.message || '',
          muteEmail: pr.muteEmail ?? false,
          isASubscription: pr.isASubscription ?? false,
          subscriptionId: pr.subscriptionId ?? null,
        });
        this.form.get('referenceDoctype')?.disable();
        if (pr.companyId) {
          this.loadBankAccounts(pr.companyId);
        }
      },
      error: (err: any) => {
        this.loading.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      },
    });
  }

  private loadBankAccounts(companyId: string): void {
    if (!this.bankAccountService) return;
    this.bankAccountService.getList({ companyId: companyId || undefined, maxResultCount: 100 }).subscribe({
      next: res => this.bankAccounts.set(res.items ?? []),
      error: () => this.bankAccounts.set([]),
    });
  }

  onDoctypeChange(): void {
    const dt = this.form.get('referenceDoctype')?.value || 'SalesInvoice';
    const isOut = dt === 'PurchaseInvoice' || dt === 'PurchaseOrder';
    this.referenceDefaults.set(null);
    this.form.patchValue({
      referenceId: '',
      partyType: isOut ? 'Supplier' : 'Customer',
      partyId: '',
      partyName: '',
      grandTotal: null,
      bankAccountId: '',
      paymentGateway: '',
      paymentUrl: '',
      emailTo: '',
      subject: '',
      message: '',
      isASubscription: false,
      subscriptionId: null,
    });
    this.loadReferenceDocuments(dt);
  }

  private loadReferenceDocuments(doctype: string, ensureId?: string): void {
    const companyId = this.companyContext?.currentCompanyId() || undefined;
    const params = { companyId, maxResultCount: 100 };

    if (doctype === 'SalesInvoice' && this.salesInvoiceService) {
      this.salesInvoiceService.getList(params).subscribe({
        next: res => {
          const opts = (res.items ?? [])
            .filter(i => i.status === 'Posted' && (i.outstandingAmount ?? i.grandTotal ?? 0) > 0 || i.id === ensureId)
            .map(i => ({
              id: i.id!,
              label: i.invoiceNumber || i.id!,
              partyName: i.customerName ?? undefined,
              amount: i.outstandingAmount ?? i.grandTotal,
              currency: i.currencyCode,
            }));
          this.referenceOptions.set(opts);
        },
        error: () => this.referenceOptions.set([]),
      });
    } else if (doctype === 'SalesOrder' && this.salesOrderService) {
      this.salesOrderService.getList(params).subscribe({
        next: res => {
          const opts = (res.items ?? [])
            .filter(o => (o.status !== 'Draft' && o.status !== 'Cancelled' && o.status !== 'Closed') || o.id === ensureId)
            .map(o => ({
              id: o.id!,
              label: o.orderNumber || o.id!,
              partyName: o.customerName ?? undefined,
              amount: o.grandTotal,
              currency: o.currencyCode,
            }));
          this.referenceOptions.set(opts);
        },
        error: () => this.referenceOptions.set([]),
      });
    } else if (doctype === 'PurchaseInvoice' && this.purchaseInvoiceService) {
      this.purchaseInvoiceService.getList(params).subscribe({
        next: res => {
          const opts = (res.items ?? [])
            .filter(i => (i.status === 'Posted' && (i.outstandingAmount ?? i.grandTotal ?? 0) > 0) || i.id === ensureId)
            .map(i => ({
              id: i.id!,
              label: i.invoiceNumber || i.id!,
              partyName: i.supplierName ?? undefined,
              amount: i.outstandingAmount ?? i.grandTotal,
              currency: i.currencyCode,
            }));
          this.referenceOptions.set(opts);
        },
        error: () => this.referenceOptions.set([]),
      });
    } else if (doctype === 'PurchaseOrder' && this.purchaseOrderService) {
      this.purchaseOrderService.getList(params).subscribe({
        next: res => {
          const opts = (res.items ?? [])
            .filter(o => (o.status !== 'Draft' && o.status !== 'Cancelled' && o.status !== 'Closed') || o.id === ensureId)
            .map(o => ({
              id: o.id!,
              label: o.orderNumber || o.id!,
              partyName: o.supplierName ?? undefined,
              amount: o.grandTotal,
              currency: o.currencyCode,
            }));
          this.referenceOptions.set(opts);
        },
        error: () => this.referenceOptions.set([]),
      });
    } else {
      this.referenceOptions.set([]);
    }
  }

  onReferenceSelected(): void {
    const dt = this.form.get('referenceDoctype')?.value;
    const refId = this.form.get('referenceId')?.value;
    if (!dt || !refId) {
      this.referenceDefaults.set(null);
      return;
    }
    this.fetchReferenceDefaults(dt, refId);
  }

  private fetchReferenceDefaults(doctype: string, refId: string): void {
    this.service.getReferenceDefaults(doctype, refId).subscribe({
      next: defs => {
        this.referenceDefaults.set(defs);
        this.form.patchValue({
          companyId: defs.companyId || this.form.get('companyId')?.value,
          partyType: defs.partyType || (this.isOutward() ? 'Supplier' : 'Customer'),
          partyId: defs.partyId || '',
          partyName: defs.partyName || '',
          grandTotal: (defs.remainingRequestableAmount ?? 0) > 0 ? defs.remainingRequestableAmount : null,
          currency: defs.currency || 'MYR',
          bankAccountId: defs.defaultBankAccountId || '',
          emailTo: defs.emailTo || '',
          subject: defs.suggestedSubject || '',
          message: defs.suggestedMessage || '',
          isASubscription: defs.isASubscription ?? false,
          subscriptionId: defs.subscriptionId ?? null,
        });
        if (defs.companyId) {
          this.loadBankAccounts(defs.companyId);
        }
        // Ensure selected reference appears in dropdown even if outside top-100 page
        if (defs.referenceId && !this.referenceOptions().some(o => o.id === defs.referenceId)) {
          this.referenceOptions.update(list => [
            {
              id: defs.referenceId!,
              label: defs.referenceNumber || defs.referenceId!,
              partyName: defs.partyName ?? undefined,
              amount: defs.remainingRequestableAmount,
              currency: defs.currency,
            },
            ...list,
          ]);
        }
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  onBankAccountChange(): void {
    if (this.form.get('bankAccountId')?.value) {
      this.form.patchValue({ paymentGateway: '', paymentUrl: '' });
    }
  }

  onGatewayChange(): void {
    if (this.form.get('paymentGateway')?.value?.trim()) {
      this.form.patchValue({ bankAccountId: '' });
    }
  }

  save(): void {
    if (this.form.invalid) return;
    this.saving.set(true);
    const raw = this.form.getRawValue();

    if (this.isEditMode()) {
      const input: UpdatePaymentRequestDto = {
        grandTotal: Number(raw.grandTotal),
        currency: raw.currency || 'MYR',
        bankAccountId: raw.bankAccountId || null,
        paymentGateway: this.isOutward() ? null : (raw.paymentGateway || null),
        paymentUrl: this.isOutward() ? null : (raw.paymentUrl || null),
        emailTo: raw.emailTo || null,
        subject: raw.subject || null,
        message: raw.message || null,
        muteEmail: !!raw.muteEmail,
      };
      this.service.update(this.editId()!, input).subscribe({
        next: res => {
          this.saving.set(false);
          this.toaster.success(this.l.instant('::SuccessfullyUpdated'));
          this.router.navigate(['/accounting/payment-requests', res.id]);
        },
        error: (err: any) => {
          this.saving.set(false);
          this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
        },
      });
      return;
    }

    const input: CreatePaymentRequestDto = {
      companyId: raw.companyId || this.companyContext?.currentCompanyId() || '',
      paymentRequestType: this.paymentRequestType(),
      referenceDoctype: raw.referenceDoctype,
      referenceId: raw.referenceId,
      partyType: raw.partyType || (this.isOutward() ? 'Supplier' : 'Customer'),
      partyId: raw.partyId,
      partyName: raw.partyName || null,
      grandTotal: Number(raw.grandTotal),
      currency: raw.currency || 'MYR',
      bankAccountId: raw.bankAccountId || null,
      paymentGateway: this.isOutward() ? null : (raw.paymentGateway || null),
      paymentUrl: this.isOutward() ? null : (raw.paymentUrl || null),
      emailTo: raw.emailTo || null,
      subject: raw.subject || null,
      message: raw.message || null,
      muteEmail: !!raw.muteEmail,
      isASubscription: !!raw.isASubscription,
      subscriptionId: raw.subscriptionId || null,
    };

    this.service.create(input).subscribe({
      next: res => {
        this.saving.set(false);
        this.toaster.success(this.l.instant('::SuccessfullyCreated'));
        this.router.navigate(['/accounting/payment-requests', res.id]);
      },
      error: (err: any) => {
        this.saving.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      },
    });
  }
}
