import { Component, inject, signal, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule, ReactiveFormsModule, FormBuilder, Validators } from '@angular/forms';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { CompanyService } from '../../proxy/core/company.service';
import { FiscalYearService } from '../../proxy/accounting/fiscal-year.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import type { CompanyDto } from '../../proxy/core/models';
import type { FiscalYearDto } from '../../proxy/accounting/models';

@Component({
  selector: 'app-fiscal-year-list',
  standalone: true,
  imports: [CommonModule, FormsModule, ReactiveFormsModule, PageModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::FiscalYears' | abpLocalization">
      <!-- Create form -->
      <div class="card mb-4">
        <div class="card-header"><h6 class="card-title mb-0"><i class="fa fa-plus me-2"></i>{{ '::CreateFiscalYear' | abpLocalization }}</h6></div>
        <div class="card-body">
          <form [formGroup]="form" (ngSubmit)="create()" class="row g-3 align-items-end">
            <div class="col-md-3">
              <label class="form-label">{{ '::Company' | abpLocalization }}</label>
              <select class="form-select" formControlName="companyId">
                <option value="" disabled>{{ '::SelectCompany' | abpLocalization }}</option>
                @for (c of companies(); track c.id) { <option [value]="c.id">{{ c.name }}</option> }
              </select>
            </div>
            <div class="col-md-2">
              <label class="form-label">{{ '::Name' | abpLocalization }}</label>
              <input type="text" class="form-control" formControlName="name" [placeholder]="'::Placeholder:FiscalYearExample' | abpLocalization" />
            </div>
            <div class="col-md-2">
              <label class="form-label">{{ '::StartDate' | abpLocalization }}</label>
              <input type="date" class="form-control" formControlName="startDate" />
            </div>
            <div class="col-md-2">
              <label class="form-label">{{ '::EndDate' | abpLocalization }}</label>
              <input type="date" class="form-control" formControlName="endDate" />
            </div>
            <div class="col-md-2">
              <button type="submit" class="btn btn-primary" [disabled]="form.invalid">
                <i class="fa fa-plus me-1"></i>{{ '::Create' | abpLocalization }}
              </button>
            </div>
          </form>
        </div>
      </div>

      <!-- Current Fiscal Year Banner -->
      @if (companies().length > 0) {
        <div class="card mb-4 border-primary">
          <div class="card-body py-2 d-flex flex-wrap justify-content-between align-items-center gap-2">
            <div class="d-flex align-items-center gap-2">
              <i class="fa fa-calendar-check text-primary"></i>
              <strong>{{ '::CurrentFiscalYear' | abpLocalization }}:</strong>
              @if (currentFiscalYear(); as cur) {
                <span class="badge bg-primary">{{ cur.name }}</span>
                <span class="text-muted small">{{ cur.startDate | date:'dd/MM/yyyy' }} - {{ cur.endDate | date:'dd/MM/yyyy' }}</span>
              } @else {
                <span class="text-muted small">—</span>
              }
            </div>
            <div class="d-flex align-items-center gap-2">
              <select class="form-select form-select-sm" style="min-width: 200px;"
                [ngModel]="selectedCompanyId()" (ngModelChange)="loadCurrentFiscalYear($event)">
                @for (c of companies(); track c.id) { <option [value]="c.id">{{ c.name }}</option> }
              </select>
            </div>
          </div>
        </div>
      }

      <!-- List -->
      @if (isLoading()) {
        <div class="text-center py-5"><div class="spinner-border text-primary"></div></div>
      } @else if (fiscalYears().length === 0) {
        <div class="text-center py-5 text-muted">
          <i class="fa fa-calendar-days fa-3x mb-3"></i>
          <p>{{ '::NoFiscalYearsYet' | abpLocalization }}</p>
        </div>
      } @else {
        <div class="card">
          <div class="card-body p-0">
            <table class="table table-hover mb-0">
              <thead>
                <tr>
                  <th class="ps-3">{{ '::Name' | abpLocalization }}</th>
                  <th>{{ '::StartDate' | abpLocalization }}</th>
                  <th>{{ '::EndDate' | abpLocalization }}</th>
                  <th class="text-center">{{ '::Status' | abpLocalization }}</th>
                </tr>
              </thead>
              <tbody>
                @for (fy of fiscalYears(); track fy.id) {
                  <tr>
                    <td class="ps-3 fw-bold">
                      {{ fy.name }}
                      @if (currentFiscalYear()?.id === fy.id) {
                        <span class="badge bg-primary ms-1">{{ '::CurrentFiscalYear' | abpLocalization }}</span>
                      }
                    </td>
                    <td>{{ fy.startDate | date:'dd/MM/yyyy' }}</td>
                    <td>{{ fy.endDate | date:'dd/MM/yyyy' }}</td>
                    <td class="text-center">
                      @if (fy.isClosed) { <span class="badge bg-secondary">Closed</span> }
                      @else { <span class="badge bg-success">Open</span> }
                    </td>
                    <td class="text-end">
                      @if (!fy.isClosed) {
                        <button class="btn btn-outline-warning btn-sm" (click)="closeFy(fy.id!)">
                          <i class="fa fa-lock me-1"></i>Close
                        </button>
                      }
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
export class FiscalYearListComponent implements OnInit {
  private fb = inject(FormBuilder);
  private fiscalYearService = inject(FiscalYearService);
  private companyService = inject(CompanyService);
  private companyContext = inject(CompanyContextService);
  private toaster = inject(ToasterService);
  private confirmation = inject(ConfirmationService);

  companies = signal<CompanyDto[]>([]);
  fiscalYears = signal<FiscalYearDto[]>([]);
  selectedCompanyId = signal('');
  currentFiscalYear = signal<FiscalYearDto | null>(null);
  isLoading = signal(true);

  form = this.fb.group({
    companyId: ['', Validators.required],
    name: ['', Validators.required],
    startDate: ['', Validators.required],
    endDate: ['', Validators.required],
  });

  ngOnInit(): void {
    const contextId = this.companyContext.currentCompanyId();
    this.companyService.getList({ skipCount: 0, maxResultCount: 100, sorting: '' })
      .subscribe(res => {
        const list = res.items ?? [];
        this.companies.set(list);
        const initialId = contextId || list[0]?.id || '';
        if (initialId) {
          this.loadCurrentFiscalYear(initialId);
        }
      });
    this.loadFiscalYears();
  }

  loadCurrentFiscalYear(companyId: string): void {
    this.selectedCompanyId.set(companyId);
    if (!companyId) {
      this.currentFiscalYear.set(null);
      return;
    }
    this.fiscalYearService.getCurrent(companyId).subscribe({
      next: fy => this.currentFiscalYear.set(fy ?? null),
      error: (err: any) => {
        this.currentFiscalYear.set(null);
        this.toaster.error(this.extractErrorMessage(err, '::OperationFailed'));
      },
    });
  }

  loadFiscalYears(): void {
    this.fiscalYearService.getList({ skipCount: 0, maxResultCount: 50, sorting: '' })
      .subscribe({
        next: res => { this.fiscalYears.set(res.items ?? []); this.isLoading.set(false); },
        error: (err: any) => {
          this.isLoading.set(false);
          this.toaster.error(this.extractErrorMessage(err, '::OperationFailed'));
        },
      });
  }

  create(): void {
    if (this.form.invalid) return;
    this.fiscalYearService.create(this.form.getRawValue() as any).subscribe({
      next: () => {
        this.toaster.success('::SuccessfullyCreated');
        this.loadFiscalYears();
        if (this.selectedCompanyId()) this.loadCurrentFiscalYear(this.selectedCompanyId());
        this.form.reset();
      },
      error: (err: any) => this.toaster.error(this.extractErrorMessage(err, '::FailedToCreate')),
    });
  }

  closeFy(id: string): void {
    this.confirmation.warn('::CloseConfirmation', '::AreYouSure').subscribe(status => {
      if (status !== Confirmation.Status.confirm) return;
      this.fiscalYearService.close(id).subscribe({
        next: () => {
          this.toaster.success('::SuccessfullyUpdated');
          this.loadFiscalYears();
          if (this.selectedCompanyId()) this.loadCurrentFiscalYear(this.selectedCompanyId());
        },
        error: (err: any) => this.toaster.error(this.extractErrorMessage(err, '::OperationFailed')),
      });
    });
  }

  private extractErrorMessage(err: any, fallback: string): string {
    return err?.error?.error?.data?.detail
      || err?.error?.error?.data?.reason
      || err?.error?.error?.message
      || fallback;
  }
}
