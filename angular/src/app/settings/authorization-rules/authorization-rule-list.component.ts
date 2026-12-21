import { Component, inject, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { AuthorizationRuleService } from '../../proxy/core/authorization-rule.service';
import type { AuthorizationRuleDto } from '../../proxy/core/models';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { PaginationComponent, type PageEvent } from '../../shared/components/pagination/pagination.component';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-authorization-rule-list',
  standalone: true,
  imports: [PaginationComponent, CommonModule, RouterModule, PageModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::AuthorizationRules' | abpLocalization">
      <div class="d-flex justify-content-end gap-2 mb-3">
        <button class="btn btn-primary btn-sm" routerLink="/settings/authorization-rules/new">
          <i class="fa fa-plus me-1"></i>{{ '::NewRule' | abpLocalization }}
        </button>
      </div>
      @if (isLoading) {
        <div class="text-center py-5"><i class="fa fa-spinner fa-spin fa-2x"></i></div>
      }
      @if (!isLoading && rules.length === 0) {
        <div class="text-center py-5">
          <i class="fa fa-shield-halved fa-3x text-muted mb-3 d-block"></i>
          <p class="text-muted">{{ '::NoAuthorizationRulesConfigured' | abpLocalization }}</p>
        </div>
      } @else if (!isLoading) {
        <div class="card"><div class="card-body">
          <table class="table table-hover mb-0">
            <thead><tr>
              <th>{{ '::TransactionType' | abpLocalization }}</th>
              <th>{{ '::BasedOn' | abpLocalization }}</th>
              <th>{{ '::Threshold' | abpLocalization }}</th>
              <th>{{ '::ApprovingRole' | abpLocalization }}</th>
              <th>{{ '::Scope' | abpLocalization }}</th>
              <th class="text-end">{{ '::Actions' | abpLocalization }}</th>
            </tr></thead>
            <tbody>
              @for (r of rules; track r.id) {
                <tr>
                  <td><span class="badge bg-primary">{{ r.transactionType }}</span></td>
                  <td>{{ r.basedOn }}</td>
                  <td class="fw-bold">
                    @if (r.basedOn?.includes('Discount')) {
                      {{ r.thresholdValue | number:'1.0-2' }}%
                    } @else {
                      {{ r.thresholdValue | number:'1.2-2' }}
                    }
                  </td>
                  <td>{{ r.approvingRole ?? '—' }}</td>
                  <td>
                    @if (r.systemUserId) { <span class="badge bg-info">{{ '::UserSpecific' | abpLocalization }}</span> }
                    @else if (r.systemRole) { <span class="badge bg-warning text-dark">{{ '::Role' | abpLocalization }}: {{ r.systemRole }}</span> }
                    @else { <span class="badge bg-light text-dark">{{ '::Global' | abpLocalization }}</span> }
                  </td>
                  <td class="text-end text-nowrap">
                    <a class="btn btn-outline-secondary btn-sm me-1" [routerLink]="['/settings/authorization-rules', r.id, 'edit']">
                      <i class="fa fa-pen"></i>
                    </a>
                    <button type="button" class="btn btn-outline-danger btn-sm" (click)="deleteRule(r)">
                      <i class="fa fa-trash"></i>
                    </button>
                  </td>
                </tr>
              }
            </tbody>
          </table>
        </div></div>
        <app-pagination [totalCount]="totalCount" [pageSize]="pageSize" [currentPage]="currentPage"
          (pageChange)="onPageChange($event)" />
      }
    </abp-page>
  `
})
export class AuthorizationRuleListComponent implements OnInit {
  private authRuleService = inject(AuthorizationRuleService);
  private companyContext = inject(CompanyContextService);
  private confirmation = inject(ConfirmationService);
  private toaster = inject(ToasterService);

  rules: AuthorizationRuleDto[] = [];
  isLoading = false;
  totalCount = 0;
  pageSize = 50;
  currentPage = 0;

  ngOnInit() { this.loadData(); }

  loadData() {
    this.isLoading = true;
    const companyId = this.companyContext.currentCompanyId();
    this.authRuleService.getList({
      skipCount: this.currentPage * this.pageSize,
      maxResultCount: this.pageSize,
      companyId: companyId || undefined,
      sorting: '',
    }).subscribe({
      next: res => { this.rules = res.items ?? []; this.totalCount = res.totalCount ?? 0; this.isLoading = false; },
      error: (err: any) => { this.isLoading = false; this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')); }
    });
  }

  deleteRule(rule: AuthorizationRuleDto) {
    if (!rule.id) return;
    this.confirmation.warn('::ConfirmDelete', '::Delete').subscribe(status => {
      if (status !== Confirmation.Status.confirm) return;
      this.authRuleService.delete(rule.id!).subscribe({
        next: () => {
          this.toaster.success('::SuccessfullyDeleted');
          this.loadData();
        },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::Error')),
      });
    });
  }

  onPageChange(e: PageEvent) { this.currentPage = e.pageIndex; this.loadData(); }
}
