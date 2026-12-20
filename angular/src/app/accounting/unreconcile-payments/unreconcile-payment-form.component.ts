import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { Router, RouterModule } from '@angular/router';
import { FormBuilder, ReactiveFormsModule, Validators } from '@angular/forms';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { UnreconcilePaymentService } from '../../proxy/accounting/unreconcile-payment.service';
import { PaymentEntryService } from '../../proxy/accounting/payment-entry.service';
import { JournalEntryService } from '../../proxy/accounting/journal-entry.service';
import type { JournalEntryDto, PaymentEntryDto } from '../../proxy/accounting/models';
import { CompanyContextService } from '../../shared/services/company-context.service';

@Component({
  selector: 'app-unreconcile-payment-form',
  standalone: true,
  imports: [CommonModule, RouterModule, ReactiveFormsModule, PageModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::New' | abpLocalization">
      <form [formGroup]="form" (ngSubmit)="save()">
        <div class="card mb-3"><div class="card-body">
          <p class="text-muted">{{ '::UnreconcilePaymentHint' | abpLocalization }}</p>
          <div class="row g-3">
            <div class="col-md-4">
              <label class="form-label" for="up-voucher-type">{{ '::VoucherType' | abpLocalization }} *</label>
              <select id="up-voucher-type" class="form-select" formControlName="voucherType" (change)="onVoucherTypeChange()">
                <option [ngValue]="0">{{ '::PaymentEntry' | abpLocalization }}</option>
                <option [ngValue]="1">{{ '::JournalEntry' | abpLocalization }}</option>
              </select>
            </div>
            <div class="col-md-8">
              <label class="form-label" for="up-voucher-id">{{ '::VoucherId' | abpLocalization }} *</label>
              @if (form.value.voucherType === 0) {
                <select id="up-voucher-id" class="form-select" formControlName="voucherId">
                  <option value="">-- {{ '::PaymentEntry' | abpLocalization }} --</option>
                  @for (pe of paymentEntries(); track pe.id) {
                    <option [value]="pe.id">{{ pe.paymentNumber || pe.id }}{{ pe.postingDate ? (' — ' + (pe.postingDate | date:'dd/MM/yyyy')) : '' }}</option>
                  }
                </select>
              } @else {
                <select id="up-voucher-id" class="form-select" formControlName="voucherId">
                  <option value="">-- {{ '::JournalEntry' | abpLocalization }} --</option>
                  @for (je of journalEntries(); track je.id) {
                    <option [value]="je.id">{{ je.entryNumber || je.id }}{{ je.postingDate ? (' — ' + (je.postingDate | date:'dd/MM/yyyy')) : '' }}</option>
                  }
                </select>
              }
            </div>
          </div>
        </div></div>
        <div class="d-flex justify-content-end gap-2">
          <a class="btn btn-secondary" routerLink="/accounting/unreconcile-payments">{{ '::Cancel' | abpLocalization }}</a>
          <button type="submit" class="btn btn-primary" [disabled]="form.invalid">
            <i class="fa fa-search me-1"></i>{{ '::LoadAllocations' | abpLocalization }}
          </button>
        </div>
      </form>
    </abp-page>
  `,
})
export class UnreconcilePaymentFormComponent implements OnInit {
  private fb = inject(FormBuilder);
  private router = inject(Router);
  private service = inject(UnreconcilePaymentService);
  private paymentEntryService = inject(PaymentEntryService);
  private journalEntryService = inject(JournalEntryService);
  private toaster = inject(ToasterService);
  private companyContext = inject(CompanyContextService);

  paymentEntries = signal<PaymentEntryDto[]>([]);
  journalEntries = signal<JournalEntryDto[]>([]);

  form = this.fb.group({
    voucherType: [0],
    voucherId: ['', Validators.required],
  });

  ngOnInit(): void {
    const companyId = this.companyContext.currentCompanyId() || undefined;
    this.paymentEntryService.getList({ companyId, skipCount: 0, maxResultCount: 200, sorting: '' }).subscribe({
      next: res => this.paymentEntries.set((res.items ?? []).filter(p => p.status === 'Submitted' || p.status === 'Posted' || !p.status)),
      error: (err: any) => this.toaster.error(this.extractErrorMessage(err, '::OperationFailed')),
    });
    this.journalEntryService.getList({ companyId, skipCount: 0, maxResultCount: 200, sorting: '' }).subscribe({
      next: res => this.journalEntries.set((res.items ?? []).filter(j => j.status === 'Posted' || j.status === 'Submitted' || !j.status)),
      error: (err: any) => this.toaster.error(this.extractErrorMessage(err, '::OperationFailed')),
    });
  }

  onVoucherTypeChange(): void {
    this.form.patchValue({ voucherId: '' });
  }

  save(): void {
    if (this.form.invalid) return;
    const val = this.form.getRawValue();
    const companyId = this.companyContext.currentCompanyId();
    this.service.create({
      companyId: companyId!,
      voucherType: Number(val.voucherType),
      voucherId: val.voucherId!,
    }).subscribe({
      next: (created) => this.router.navigate(['/accounting/unreconcile-payments', created.id]),
      error: (err: any) => this.toaster.error(this.extractErrorMessage(err, '::OperationFailed')),
    });
  }

  private extractErrorMessage(err: any, fallback: string): string {
    return err?.error?.error?.data?.detail
      || err?.error?.error?.data?.reason
      || err?.error?.error?.message
      || fallback;
  }
}
