import { Component, inject, signal, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ReactiveFormsModule, FormBuilder, Validators } from '@angular/forms';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { CurrencyExchangeService } from '../../proxy/accounting/currency-exchange.service';
import type { CurrencyExchangeDto } from '../../proxy/accounting/models';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { todayLocalDate } from '../../shared/utils/date-defaults.util';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-currency-exchange',
  standalone: true,
  imports: [CommonModule, ReactiveFormsModule, PageModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::CurrencyExchangeRates' | abpLocalization">
      <!-- Add new rate form -->
      <div class="card mb-4">
        <div class="card-header"><h6 class="card-title mb-0"><i class="fa fa-plus me-2"></i>{{ '::AddRate' | abpLocalization }}</h6></div>
        <div class="card-body">
          <form [formGroup]="form" (ngSubmit)="addRate()" class="row g-3 align-items-end">
            <div class="col-md-2">
              <label class="form-label">{{ '::FromCurrency' | abpLocalization }}</label>
              <input type="text" class="form-control" formControlName="fromCurrency" maxlength="3" [placeholder]="'::Placeholder:FromCurrency' | abpLocalization" />
            </div>
            <div class="col-md-2">
              <label class="form-label">{{ '::ToCurrency' | abpLocalization }}</label>
              <input type="text" class="form-control" formControlName="toCurrency" maxlength="3" [placeholder]="'::Placeholder:ToCurrency' | abpLocalization" />
            </div>
            <div class="col-md-2">
              <label class="form-label">{{ '::ExchangeRate' | abpLocalization }}</label>
              <input type="number" class="form-control" formControlName="exchangeRate" step="0.000001" min="0.000001" />
            </div>
            <div class="col-md-2">
              <label class="form-label">{{ '::Date' | abpLocalization }}</label>
              <input type="date" class="form-control" formControlName="date" />
            </div>
            <div class="col-md-2">
              <button type="submit" class="btn btn-primary" [disabled]="form.invalid">
                <i class="fa fa-plus me-1"></i>{{ '::Add' | abpLocalization }}
              </button>
            </div>
          </form>
        </div>
      </div>

      <!-- Existing rates -->
      @if (isLoading()) {
        <div class="text-center py-5"><div class="spinner-border text-primary"></div></div>
      } @else if (rates().length === 0) {
        <div class="text-center py-5 text-muted">
          <i class="fa fa-exchange-alt fa-3x mb-3"></i>
          <p>{{ '::NoRatesYet' | abpLocalization }}</p>
        </div>
      } @else {
        <div class="card">
          <div class="card-body p-0">
            <table class="table table-hover mb-0">
              <thead>
                <tr>
                  <th class="ps-3">{{ '::FromCurrency' | abpLocalization }}</th>
                  <th>{{ '::ToCurrency' | abpLocalization }}</th>
                  <th class="text-end">{{ '::ExchangeRate' | abpLocalization }}</th>
                  <th>{{ '::Date' | abpLocalization }}</th>
                  <th class="pe-3"></th>
                </tr>
              </thead>
              <tbody>
                @for (rate of rates(); track rate.id) {
                  <tr>
                    <td class="ps-3 fw-bold">{{ rate.fromCurrency }}</td>
                    <td>{{ rate.toCurrency }}</td>
                    <td class="text-end font-monospace">{{ rate.exchangeRate | number:'1.6-6' }}</td>
                    <td>{{ rate.date | date:'dd/MM/yyyy' }}</td>
                    <td class="pe-3 text-end">
                      <button class="btn btn-sm btn-outline-danger" (click)="deleteRate(rate.id!)"><i class="fa fa-trash"></i></button>
                    </td>
                  </tr>
                }
              </tbody>
            </table>
          </div>
        </div>
      }
    </abp-page>
  `,
})
export class CurrencyExchangeComponent implements OnInit {
  private fb = inject(FormBuilder);
  private currencyExchangeService = inject(CurrencyExchangeService);
  private companyContext = inject(CompanyContextService);
  private toaster = inject(ToasterService);
  private confirmation = inject(ConfirmationService);

  rates = signal<CurrencyExchangeDto[]>([]);
  isLoading = signal(true);

  form = this.fb.group({
    fromCurrency: [this.getDefaultFromCurrency(), [Validators.required, Validators.maxLength(3)]],
    toCurrency: [this.companyContext.currentCurrency?.() || 'MYR', [Validators.required, Validators.maxLength(3)]],
    exchangeRate: [4.5, [Validators.required, Validators.min(0.000001)]],
    date: [todayLocalDate(), Validators.required],
  });

  private getDefaultFromCurrency(): string {
    const companyCurrency = this.companyContext.currentCurrency?.() || 'MYR';
    return companyCurrency === 'USD' ? 'EUR' : 'USD';
  }

  ngOnInit(): void { this.loadRates(); }

  loadRates(): void {
    this.currencyExchangeService.getList({ skipCount: 0, maxResultCount: 100 } as any)
      .subscribe({
        next: res => { this.rates.set(res.items ?? []); this.isLoading.set(false); },
        error: (err: any) => {
          this.isLoading.set(false);
          this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
        },
      });
  }

  addRate(): void {
    if (this.form.invalid) return;
    const raw = this.form.getRawValue();
    const fromCurrency = (raw.fromCurrency ?? '').trim().toUpperCase();
    const toCurrency = (raw.toCurrency ?? '').trim().toUpperCase();
    if (!fromCurrency || !toCurrency) {
      this.toaster.error('::RequiredField');
      return;
    }
    if (fromCurrency === toCurrency) {
      this.toaster.error('::ValidationFailed');
      return;
    }

    this.currencyExchangeService.create({ ...raw, fromCurrency, toCurrency } as any)
      .subscribe({
        next: () => { this.toaster.success('::SuccessfullyCreated'); this.loadRates(); },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToCreate')),
      });
  }

  deleteRate(id: string): void {
    this.confirmation.warn('::AreYouSureToDelete', '::AreYouSure').subscribe((status) => {
      if (status !== Confirmation.Status.confirm) return;
      this.currencyExchangeService.delete(id).subscribe({
        next: () => { this.toaster.success('::SuccessfullyDeleted'); this.loadRates(); },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToDelete')),
      });
    });
  }
}
