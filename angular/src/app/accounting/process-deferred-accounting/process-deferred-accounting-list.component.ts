import { Component, OnInit, inject, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { RouterModule } from '@angular/router';
import { FormsModule } from '@angular/forms';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { ProcessDeferredAccountingService } from '../../proxy/accounting/process-deferred-accounting.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { DeferredAccountingType } from '../../proxy/accounting/deferred-accounting-type.enum';
import type { ProcessDeferredAccountingDto } from '../../proxy/accounting/models';
import { PageEvent, PaginationComponent } from '../../shared/components/pagination/pagination.component';

@Component({
  selector: 'app-process-deferred-accounting-list',
  standalone: true,
  imports: [CommonModule, RouterModule, FormsModule, LocalizationPipe, PaginationComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <div class="card">
      <div class="card-header d-flex justify-content-between align-items-center">
        <h5 class="card-title mb-0">{{ '::ProcessDeferredAccounting' | abpLocalization }}</h5>
        <a routerLink="/accounting/process-deferred-accounting/new" class="btn btn-primary btn-sm">
          <i class="fa fa-plus me-1"></i>{{ '::NewDeferredProcess' | abpLocalization }}
        </a>
      </div>
      <div class="card-body">
        <div class="row g-2 mb-3">
          <div class="col-md-4">
            <input type="text" class="form-control form-control-sm" [placeholder]="'::Placeholder:SearchByNumber' | abpLocalization"
              [(ngModel)]="filterText" (ngModelChange)="onFilterChange()">
          </div>
          <div class="col-md-3">
            <select class="form-select form-select-sm" [(ngModel)]="selectedType" (ngModelChange)="onFilterChange()">
              <option [ngValue]="null">{{ '::AllTypes' | abpLocalization }}</option>
              <option [ngValue]="DeferredAccountingType.Income">{{ '::IncomeRevenue' | abpLocalization }}</option>
              <option [ngValue]="DeferredAccountingType.Expense">{{ '::Expense' | abpLocalization }}</option>
            </select>
          </div>
          <div class="col-md-3">
            <input type="date" class="form-control form-control-sm" [(ngModel)]="fromDate" (ngModelChange)="onFilterChange()">
          </div>
          <div class="col-md-2">
            <button class="btn btn-outline-secondary btn-sm w-100" (click)="resetFilters()">{{ '::Reset' | abpLocalization }}</button>
          </div>
        </div>

        <div class="table-responsive">
          <table class="table table-hover table-bordered table-sm align-middle">
            <thead class="table-light">
              <tr>
                <th>{{ '::ProcessNo' | abpLocalization }}</th>
                <th>{{ '::Company' | abpLocalization }}</th>
                <th>{{ '::Type' | abpLocalization }}</th>
                <th>{{ '::PostingDate' | abpLocalization }}</th>
                <th>{{ '::ServicePeriod' | abpLocalization }}</th>
                <th class="text-center">{{ '::Entries' | abpLocalization }}</th>
                <th class="text-center">{{ '::Status' | abpLocalization }}</th>
                <th class="text-center">{{ '::Action' | abpLocalization }}</th>
              </tr>
            </thead>
            <tbody>
              @for (item of items; track item.id) {
                <tr>
                  <td class="fw-bold">
                    <a [routerLink]="['/accounting/process-deferred-accounting', item.id]">{{ item.processNumber }}</a>
                  </td>
                  <td>{{ item.companyName || '—' }}</td>
                  <td>
                    <span class="badge" [ngClass]="item.type === DeferredAccountingType.Income ? 'bg-info text-dark' : 'bg-primary'">
                      {{ (item.type === DeferredAccountingType.Income ? '::Income' : '::Expense') | abpLocalization }}
                    </span>
                  </td>
                  <td>{{ item.postingDate | date:'yyyy-MM-dd' }}</td>
                  <td>{{ item.startDate | date:'yyyy-MM-dd' }} ~ {{ item.endDate | date:'yyyy-MM-dd' }}</td>
                  <td class="text-center fw-bold">{{ item.entriesProcessed }}</td>
                  <td class="text-center">
                    @if (item.isCancelled) {
                      <span class="badge bg-danger">{{ '::Cancelled' | abpLocalization }}</span>
                    } @else if (item.isSubmitted) {
                      <span class="badge bg-success">{{ '::Submitted' | abpLocalization }}</span>
                    } @else {
                      <span class="badge bg-warning text-dark">{{ '::Draft' | abpLocalization }}</span>
                    }
                  </td>
                  <td class="text-center">
                    <a [routerLink]="['/accounting/process-deferred-accounting', item.id]" class="btn btn-outline-primary btn-sm p-1">
                      <i class="fa fa-eye"></i>
                    </a>
                  </td>
                </tr>
              } @empty {
                <tr>
                  <td colspan="8" class="text-center py-4 text-muted">{{ '::NoProcessDeferredAccountingFound' | abpLocalization }}</td>
                </tr>
              }
            </tbody>
          </table>
        </div>
        <app-pagination
          [totalCount]="totalCount"
          [pageSize]="pageSize"
          [currentPage]="currentPage"
          (pageChange)="onPageChange($event)">
        </app-pagination>
      </div>
    </div>
  `
})
export class ProcessDeferredAccountingListComponent implements OnInit {
  private service = inject(ProcessDeferredAccountingService);
  private companyContext = inject(CompanyContextService);
  private toaster = inject(ToasterService);

  DeferredAccountingType = DeferredAccountingType;
  items: ProcessDeferredAccountingDto[] = [];
  totalCount = 0;
  pageSize = 20;
  currentPage = 0;
  filterText = '';
  selectedType: DeferredAccountingType | null = null;
  fromDate: string | null = null;

  ngOnInit() {
    this.loadList();
  }

  onFilterChange() {
    this.currentPage = 0;
    this.loadList();
  }

  onPageChange(event: PageEvent) {
    this.currentPage = event.pageIndex;
    this.pageSize = event.pageSize;
    this.loadList();
  }

  loadList() {
    const companyId = this.companyContext.currentCompanyId() || undefined;
    this.service.getList({
      companyId,
      filter: this.filterText,
      type: this.selectedType,
      fromDate: this.fromDate,
      skipCount: this.currentPage * this.pageSize,
      maxResultCount: this.pageSize,
    }).subscribe({
      next: res => {
        this.items = res.items || [];
        this.totalCount = res.totalCount ?? 0;
      },
      error: (err: any) => this.toaster.error(this.extractErrorMessage(err, '::OperationFailed')),
    });
  }

  private extractErrorMessage(err: any, fallback: string): string {
    return err?.error?.error?.data?.detail
      || err?.error?.error?.data?.reason
      || err?.error?.error?.message
      || fallback;
  }

  resetFilters() {
    this.filterText = '';
    this.selectedType = null;
    this.fromDate = null;
    this.currentPage = 0;
    this.loadList();
  }
}
