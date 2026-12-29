import { Component, inject, signal, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { SalarySlipService } from '../../proxy/human-resources/salary-slip.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import type { SalarySlipDto } from '../../proxy/human-resources/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';
import { StatusBadgeComponent } from '../../shared/components/status-badge/status-badge.component';
import { PaginationComponent, type PageEvent } from '../../shared/components/pagination/pagination.component';

@Component({
  selector: 'app-salary-slip-list',
  standalone: true,
  imports: [PaginationComponent, StatusBadgeComponent, CommonModule, FormsModule, RouterModule, PageModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::SalarySlips' | abpLocalization">
      <div class="d-flex flex-wrap justify-content-between align-items-center gap-2 mb-3">
        <div class="d-flex flex-wrap gap-2">
          <select class="form-select form-select-sm" style="width: 150px;" [ngModel]="statusFilter" (ngModelChange)="onStatusChange($event)">
            <option value="">{{ '::AllStatuses' | abpLocalization }}</option>
            <option value="Draft">{{ '::Draft' | abpLocalization }}</option>
            <option value="Submitted">{{ '::Submitted' | abpLocalization }}</option>
            <option value="Cancelled">{{ '::Cancelled' | abpLocalization }}</option>
          </select>
          <div class="input-group input-group-sm" style="width: 240px;">
            <span class="input-group-text"><i class="fa fa-search"></i></span>
            <input type="text" class="form-control"
              [placeholder]="'::Search' | abpLocalization"
              [ngModel]="searchTerm"
              (ngModelChange)="onSearch($event)" />
          </div>
        </div>
        <a routerLink="/hr/salary-slips/new" class="btn btn-primary btn-sm">
          <i class="fa fa-plus me-1"></i>{{ '::NewSalarySlip' | abpLocalization }}
        </a>
      </div>
      @if (isLoading()) {
        <div class="text-center py-5"><div class="spinner-border text-primary"></div></div>
      } @else if (slips().length === 0) {
        <div class="text-center py-5 text-muted">
          <i class="fa fa-file-invoice-dollar fa-3x mb-3"></i>
          <p>{{ '::NoSalarySlipsYet' | abpLocalization }}</p>
        </div>
      } @else {
        <div class="card">
          <div class="card-body p-0">
            <table class="table table-hover mb-0">
              <thead>
                <tr>
                  <th class="ps-3">{{ '::Employee' | abpLocalization }}</th>
                  <th>{{ '::Period' | abpLocalization }}</th>
                  <th class="text-end">{{ '::Gross' | abpLocalization }}</th>
                  <th class="text-end">{{ '::Deductions' | abpLocalization }}</th>
                  <th class="text-end">{{ '::NetPay' | abpLocalization }}</th>
                  <th class="text-center">{{ '::Status' | abpLocalization }}</th>
                  <th class="pe-3"></th>
                </tr>
              </thead>
              <tbody>
                @for (slip of slips(); track slip.id) {
                  <tr>
                    <td class="ps-3">{{ slip.employeeName ?? '—' }}</td>
                    <td>{{ slip.startDate | date:'MMM yyyy' }}</td>
                    <td class="text-end font-monospace">{{ slip.grossAmount | number:'1.2-2' }}</td>
                    <td class="text-end font-monospace text-danger">{{ slip.totalDeductions | number:'1.2-2' }}</td>
                    <td class="text-end font-monospace fw-bold">{{ slip.netAmount | number:'1.2-2' }}</td>
                    <td class="text-center">
                      <app-status-badge [status]="slip.status" />
                    </td>
                    <td class="pe-3 text-end">
                      <a [routerLink]="['/hr/salary-slips', slip.id]" class="btn btn-sm btn-outline-primary">
                        <i class="fa fa-eye"></i>
                      </a>
                    </td>
                  </tr>
                }
              </tbody>
            </table>
          </div>
        </div>
      }
      <app-pagination [totalCount]="totalCount" [pageSize]="pageSize" [currentPage]="currentPage" (pageChange)="onPageChange($event)" />
  </abp-page>
  `,
})
export class SalarySlipListComponent implements OnInit {
  private salarySlipService = inject(SalarySlipService);
  private toaster = inject(ToasterService);
  private companyContext = inject(CompanyContextService);
  slips = signal<SalarySlipDto[]>([]);
  isLoading = signal(true);
  totalCount = 0;

  currentPage = 0;
  pageSize = 20;
  searchTerm = '';
  statusFilter = '';

  ngOnInit(): void {
    this.load();
  }

  load(): void {
    this.isLoading.set(true);
    const companyId = this.companyContext.currentCompanyId() || undefined;
    this.salarySlipService.getList({
      companyId,
      filter: this.searchTerm || undefined,
      status: this.statusFilter || undefined,
      skipCount: this.currentPage * this.pageSize,
      maxResultCount: this.pageSize,
      sorting: '',
    } as any)
      .subscribe({
        next: res => { this.slips.set(res.items ?? []); this.totalCount = res.totalCount ?? 0; this.isLoading.set(false); },
        error: (err: any) => {
          this.isLoading.set(false);
          this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
        },
      });
  }

  onSearch(term: string): void {
    this.searchTerm = term;
    this.currentPage = 0;
    this.load();
  }

  onStatusChange(status: string): void {
    this.statusFilter = status;
    this.currentPage = 0;
    this.load();
  }

  onPageChange(event: PageEvent): void { this.currentPage = event.pageIndex; this.load(); }
}