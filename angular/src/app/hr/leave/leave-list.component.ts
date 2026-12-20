import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe, LocalizationService } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { LeaveService } from '../../proxy/human-resources/leave.service';
import type { LeaveApplicationDto } from '../../proxy/human-resources/models';
import { StatusBadgeComponent } from '../../shared/components/status-badge/status-badge.component';
import { LoadingOverlayComponent } from '../../shared/components/loading-overlay/loading-overlay.component';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

import { PaginationComponent, type PageEvent } from '../../shared/components/pagination/pagination.component';

@Component({
  selector: 'app-leave-list',
  standalone: true,
  imports: [PaginationComponent, CommonModule, RouterModule, PageModule, LocalizationPipe, StatusBadgeComponent, LoadingOverlayComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::LeaveApplications' | abpLocalization">
      <div class="d-flex justify-content-end mb-3">
        <button class="btn btn-primary btn-sm" routerLink="/hr/leave/apply">
          <i class="fa fa-plus me-1"></i>{{ '::ApplyLeave' | abpLocalization }}
        </button>
      </div>
      @if (isLoading()) { <app-loading-overlay /> }
      @if (!isLoading() && items().length === 0) {
        <div class="text-center py-5">
          <i class="fa fa-calendar-minus fa-3x text-muted mb-3 d-block"></i>
          <p class="text-muted">{{ '::NoLeaveApplicationsYet' | abpLocalization }}</p>
          <button class="btn btn-primary" routerLink="/hr/leave/apply">
            <i class="fa fa-plus me-1"></i>{{ '::ApplyLeave' | abpLocalization }}
          </button>
        </div>
      } @else if (!isLoading()) {
        <div class="table-responsive">
          <table class="table table-hover align-middle">
            <thead>
              <tr>
                <th>{{ '::Employee' | abpLocalization }}</th>
                <th>{{ '::LeaveType' | abpLocalization }}</th>
                <th>{{ '::FromDate' | abpLocalization }}</th>
                <th>{{ '::ToDate' | abpLocalization }}</th>
                <th class="text-end">{{ '::Days' | abpLocalization }}</th>
                <th>{{ '::Status' | abpLocalization }}</th>
                <th></th>
              </tr>
            </thead>
            <tbody>
              @for (leave of items(); track leave.id) {
                <tr>
                  <td>{{ leave.employeeName ?? leave.employeeId }}</td>
                  <td>{{ leave.leaveTypeName }}</td>
                  <td>{{ leave.fromDate | date:'dd/MM/yyyy' }}</td>
                  <td>{{ leave.toDate | date:'dd/MM/yyyy' }}</td>
                  <td class="text-end">{{ leave.totalLeaveDays }}</td>
                  <td><app-status-badge [status]="getStatus(leave.status)" /></td>
                  <td>
                    @if (leave.status === 0) {
                      <div class="btn-group btn-group-sm">
                        <button class="btn btn-outline-success" (click)="approve(leave.id!)">
                          <i class="fa fa-check"></i>
                        </button>
                        <button class="btn btn-outline-danger" (click)="reject(leave.id!)">
                          <i class="fa fa-times"></i>
                        </button>
                      </div>
                    }
                  </td>
                </tr>
              }
            </tbody>
          </table>
        </div>
      }
      <app-pagination [totalCount]="totalCount" [pageSize]="pageSize" [currentPage]="currentPage" (pageChange)="onPageChange($event)" />
  </abp-page>
  `,
})
export class LeaveListComponent implements OnInit {
  private service = inject(LeaveService);
  private companyContext = inject(CompanyContextService);
  items = signal<LeaveApplicationDto[]>([]);
  isLoading = signal(false);
  totalCount = 0;

  currentPage = 0;
  pageSize = 20;

  ngOnInit() {
    this.load();
  }

  load() {
    this.isLoading.set(true);
    const companyId = this.companyContext.currentCompanyId();
    this.service.getList({ skipCount: this.currentPage * this.pageSize, maxResultCount: this.pageSize, companyId } as any).subscribe({
      next: r => { this.items.set(r.items ?? []); this.totalCount = r.totalCount ?? 0; this.isLoading.set(false); },
      error: (err: any) => {
        this.isLoading.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      },
    });
  }

  private localization = inject(LocalizationService);
  private toaster = inject(ToasterService);

  getStatus(s: number | undefined): string {
    const keys = ['Open', 'Approved', 'Rejected', 'Cancelled'];
    return this.localization.instant('::' + (keys[s ?? 0] ?? 'Open'));
  }

  approve(id: string) {
    this.service.approve(id).subscribe({
      next: () => { this.toaster.success('::SuccessfullyApproved'); this.load(); },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'))
    });
  }

  reject(id: string) {
    this.service.reject(id).subscribe({
      next: () => { this.toaster.success('::SuccessfullyRejected'); this.load(); },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'))
    });
  }

  onPageChange(event: PageEvent): void { this.currentPage = event.pageIndex; this.load(); }
}