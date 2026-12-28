import { Component, inject, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { RouterModule } from '@angular/router';
import { FormsModule } from '@angular/forms';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { IssueStore } from '../store/issue.store';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { StatusBadgeComponent } from '../../shared/components/status-badge/status-badge.component';
import { PaginationComponent, type PageEvent } from '../../shared/components/pagination/pagination.component';

@Component({
  selector: 'app-issue-list',
  standalone: true,
  imports: [PaginationComponent, CommonModule, RouterModule, FormsModule, PageModule, LocalizationPipe, StatusBadgeComponent],
  templateUrl: './issue-list.component.html',
  changeDetection: ChangeDetectionStrategy.Eager,
  styleUrls: ['./issue-list.component.scss'],
})
export class IssueListComponent implements OnInit {
  readonly store = inject(IssueStore);
  private companyContext = inject(CompanyContextService, { optional: true });

  searchTerm = '';
  filterStatus: number | null = null;
  filterPriority = '';
  currentPage = 0;
  pageSize = 20;

  ngOnInit(): void {
    this.loadPage();
  }

  onSearch(): void {
    this.currentPage = 0;
    this.loadPage();
  }

  private loadPage(): void {
    const companyId = this.companyContext?.currentCompanyId() || undefined;
    this.store.load({
      companyId,
      status: this.filterStatus ?? undefined,
      priority: this.filterPriority || undefined,
      filter: this.searchTerm.trim() || undefined,
      skipCount: this.currentPage * this.pageSize,
      maxResultCount: this.pageSize,
      sorting: '',
    });
  }

  getStatusLabel(status: number | undefined): string {
    return ['Open', 'Replied', 'On Hold', 'Closed', 'Cancelled'][status ?? 0] ?? 'Open';
  }

  getAgreementStatusLabel(status: number | undefined): string {
    return ['First Response Due', 'Resolution Due', 'Fulfilled', 'Failed', 'Paused'][status ?? 0] ?? '—';
  }

  getAgreementStatusClass(status: number | undefined): string {
    switch (status) {
      case 2: return 'badge bg-success';
      case 3: return 'badge bg-danger';
      case 4: return 'badge bg-secondary';
      default: return 'badge bg-warning text-dark';
    }
  }

  getPriorityClass(priority: string | undefined): string {
    switch (priority?.toLowerCase()) {
      case 'urgent': return 'text-danger fw-bold';
      case 'high': return 'text-warning fw-bold';
      case 'medium': return '';
      case 'low': return 'text-muted';
      default: return '';
    }
  }

  onPageChange(event: PageEvent): void {
    this.currentPage = event.pageIndex;
    this.loadPage();
  }
}
