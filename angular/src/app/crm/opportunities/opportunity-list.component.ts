import { Component, inject, OnInit, computed, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ConfirmationService, Confirmation } from '@abp/ng.theme.shared';
import { OpportunityStore } from '../store/opportunity.store';
import { StatusBadgeComponent } from '../../shared/components/status-badge/status-badge.component';
import { LoadingOverlayComponent } from '../../shared/components/loading-overlay/loading-overlay.component';

import { PaginationComponent, type PageEvent } from '../../shared/components/pagination/pagination.component';
import { CompanyContextService } from '../../shared/services/company-context.service';

@Component({
  selector: 'app-opportunity-list',
  standalone: true,
  imports: [PaginationComponent, CommonModule, RouterModule, PageModule, LocalizationPipe, StatusBadgeComponent, LoadingOverlayComponent],
  templateUrl: './opportunity-list.component.html',
  changeDetection: ChangeDetectionStrategy.Eager,
  styleUrls: ['./opportunity-list.component.scss'],
})
export class OpportunityListComponent implements OnInit {
  readonly store = inject(OpportunityStore);
  private confirmation = inject(ConfirmationService);
  private companyContext = inject(CompanyContextService, { optional: true });

  companyCurrency = computed(() => this.companyContext?.currentCurrency?.() || 'MYR');

  searchTerm = '';

  currentPage = 0;
  pageSize = 20;

  ngOnInit(): void {
    this.store.load({ skipCount: 0, maxResultCount: 20, sorting: '' });
  }

  onSearch(event: Event): void {
    this.searchTerm = (event.target as HTMLInputElement).value;
    this.store.setFilter({ filter: this.searchTerm });
    this.store.load({ skipCount: 0, maxResultCount: 20, sorting: '' });
  }

  delete(id: string): void {
    this.confirmation.warn('::DeleteConfirmationMessage', '::AreYouSure').subscribe((status) => {
      if (status === Confirmation.Status.confirm) {
        this.store.remove(id);
      }
    });
  }

  onPageChange(event: PageEvent): void {
    this.store.load({ skipCount: event.pageIndex * 20, maxResultCount: 20, sorting: '' });
  }
}
