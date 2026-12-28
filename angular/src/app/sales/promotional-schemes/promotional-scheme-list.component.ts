import { Component, inject, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { LoadingOverlayComponent } from '../../shared/components/loading-overlay/loading-overlay.component';
import { PaginationComponent, type PageEvent } from '../../shared/components/pagination/pagination.component';
import { PromotionalSchemeService } from '../../proxy/sales/promotional-scheme.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { pricingRuleApplyOnOptions } from '../../proxy/sales/pricing-rule-apply-on.enum';
import type { PromotionalSchemeDto } from '../../proxy/sales/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-promotional-scheme-list',
  standalone: true,
  imports: [CommonModule, FormsModule, RouterModule, PageModule, LocalizationPipe, LoadingOverlayComponent, PaginationComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::PromotionalSchemes' | abpLocalization">
      <div class="d-flex justify-content-between align-items-center flex-wrap gap-2 mb-3">
        <div class="d-flex gap-2 flex-wrap">
          <input class="form-control form-control-sm" style="width:240px"
                 [placeholder]="'::Search' | abpLocalization"
                 [(ngModel)]="searchTerm"
                 (keyup.enter)="onFilterChange()" />
          <select class="form-select form-select-sm" style="width:160px"
                  [(ngModel)]="statusFilter"
                  (change)="onFilterChange()">
            <option value="">{{ '::AllStatuses' | abpLocalization }}</option>
            <option value="Active">{{ '::Active' | abpLocalization }}</option>
            <option value="Disabled">{{ '::Disabled' | abpLocalization }}</option>
          </select>
        </div>
        <button class="btn btn-primary btn-sm" routerLink="/sales/promotional-schemes/new">
          <i class="fa fa-plus me-1"></i>{{ '::NewPromotionalScheme' | abpLocalization }}
        </button>
      </div>

      @if (isLoading) {
        <app-loading-overlay />
      }

      @if (!isLoading && schemes.length === 0) {
        <div class="text-center py-5">
          <i class="fa fa-tags fa-3x text-muted mb-3 d-block"></i>
          <p class="text-muted">{{ '::NoPromotionalSchemesYet' | abpLocalization }}</p>
          <button class="btn btn-primary" routerLink="/sales/promotional-schemes/new">
            <i class="fa fa-plus me-1"></i>{{ '::NewPromotionalScheme' | abpLocalization }}
          </button>
        </div>
      } @else if (!isLoading) {
        <div class="card">
          <div class="card-body">
            <table class="table table-hover align-middle mb-0">
              <thead>
                <tr>
                  <th>{{ '::Title' | abpLocalization }}</th>
                  <th>{{ '::ApplyOn' | abpLocalization }}</th>
                  <th>{{ '::Selling' | abpLocalization }} / {{ '::Buying' | abpLocalization }}</th>
                  <th class="text-end">{{ '::GeneratedRules' | abpLocalization }}</th>
                  <th>{{ '::ValidFrom' | abpLocalization }}</th>
                  <th>{{ '::ValidUpto' | abpLocalization }}</th>
                  <th>{{ '::Status' | abpLocalization }}</th>
                  <th class="text-end">{{ '::Actions' | abpLocalization }}</th>
                </tr>
              </thead>
              <tbody>
                @for (s of schemes; track s.id) {
                  <tr>
                    <td>
                      <a [routerLink]="['/sales/promotional-schemes', s.id]" class="fw-semibold text-primary text-decoration-none">
                        {{ s.title }}
                      </a>
                    </td>
                    <td>{{ getApplyOnLabel(s.applyOn) }}</td>
                    <td>
                      @if (s.selling) { <span class="badge bg-light text-dark border me-1">{{ '::Selling' | abpLocalization }}</span> }
                      @if (s.buying) { <span class="badge bg-light text-dark border">{{ '::Buying' | abpLocalization }}</span> }
                    </td>
                    <td class="text-end font-monospace">{{ s.generatedRuleCount ?? 0 }}</td>
                    <td>{{ s.validFrom ? (s.validFrom | date:'dd/MM/yyyy') : '—' }}</td>
                    <td>{{ s.validUpto ? (s.validUpto | date:'dd/MM/yyyy') : '—' }}</td>
                    <td>
                      @if (s.isDisabled) {
                        <span class="badge bg-secondary">{{ '::Disabled' | abpLocalization }}</span>
                      } @else {
                        <span class="badge bg-success">{{ '::Active' | abpLocalization }}</span>
                      }
                    </td>
                    <td class="text-end">
                      <div class="btn-group btn-group-sm">
                        <a class="btn btn-outline-primary" [routerLink]="['/sales/promotional-schemes', s.id]" [title]="'::Edit' | abpLocalization">
                          <i class="fa fa-pen"></i>
                        </a>
                        <button class="btn" [class]="s.isDisabled ? 'btn-outline-success' : 'btn-outline-warning'"
                                (click)="toggleDisabled(s)"
                                [title]="(s.isDisabled ? '::Enable' : '::Disable') | abpLocalization">
                          <i class="fa" [class]="s.isDisabled ? 'fa-check' : 'fa-ban'"></i>
                        </button>
                        <button class="btn btn-outline-danger" (click)="remove(s)" [title]="'::Delete' | abpLocalization">
                          <i class="fa fa-trash"></i>
                        </button>
                      </div>
                    </td>
                  </tr>
                }
              </tbody>
            </table>
          </div>
        </div>
      }

      <app-pagination
        [totalCount]="totalCount"
        [pageSize]="pageSize"
        [currentPage]="currentPage"
        (pageChange)="onPageChange($event)" />
    </abp-page>
  `,
})
export class PromotionalSchemeListComponent implements OnInit {
  private service = inject(PromotionalSchemeService);
  private confirmation = inject(ConfirmationService);
  private toaster = inject(ToasterService);
  private companyContext = inject(CompanyContextService);

  schemes: PromotionalSchemeDto[] = [];
  totalCount = 0;
  isLoading = false;

  currentPage = 0;
  pageSize = 20;
  searchTerm = '';
  statusFilter = '';

  private applyOnLabels = pricingRuleApplyOnOptions.reduce((acc, o) => ({ ...acc, [o.value as number]: o.key }), {} as Record<number, string>);

  ngOnInit(): void {
    this.load();
  }

  onFilterChange(): void {
    this.currentPage = 0;
    this.load();
  }

  load(): void {
    this.isLoading = true;
    const companyId = this.companyContext.currentCompanyId() || undefined;
    const params: any = {
      companyId,
      skipCount: this.currentPage * this.pageSize,
      maxResultCount: this.pageSize,
    };
    if (this.searchTerm) params.filter = this.searchTerm;
    if (this.statusFilter) params.status = this.statusFilter;

    this.service.getList(params).subscribe({
      next: (result) => {
        this.schemes = result.items ?? [];
        this.totalCount = result.totalCount ?? 0;
        this.isLoading = false;
      },
      error: (err: any) => { this.isLoading = false; this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')); },
    });
  }

  getApplyOnLabel(applyOn: number | undefined): string {
    return this.applyOnLabels[applyOn ?? 0] ?? '—';
  }

  toggleDisabled(s: PromotionalSchemeDto): void {
    if (!s.id) return;
    const nextDisabled = !s.isDisabled;
    this.service.setDisabled(s.id, nextDisabled).subscribe({
      next: () => {
        this.toaster.success(nextDisabled ? '::SuccessfullyDisabled' : '::SuccessfullyEnabled');
        this.load();
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  remove(s: PromotionalSchemeDto): void {
    this.confirmation.warn('::ConfirmDeletePromotionalScheme', '::AreYouSure').subscribe((status) => {
      if (status !== Confirmation.Status.confirm) return;
      this.service.delete(s.id!).subscribe({
        next: () => {
          this.toaster.success('::SuccessfullyDeleted');
          this.load();
        },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
    });
  }

  onPageChange(event: PageEvent): void { this.currentPage = event.pageIndex; this.pageSize = event.pageSize; this.load(); }
}
