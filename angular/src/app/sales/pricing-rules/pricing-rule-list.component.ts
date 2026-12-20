import { Component, inject, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { LoadingOverlayComponent } from '../../shared/components/loading-overlay/loading-overlay.component';
import { PricingRuleService } from '../../proxy/sales/pricing-rule.service';
import type { PricingRuleDto } from '../../proxy/sales/models';
import { CompanyCurrencyPipe } from '../../shared/pipes/company-currency.pipe';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

import { PaginationComponent, type PageEvent } from '../../shared/components/pagination/pagination.component';

@Component({
  selector: 'app-pricing-rule-list',
  standalone: true,
  imports: [PaginationComponent, CommonModule, RouterModule, PageModule, LocalizationPipe, LoadingOverlayComponent, CompanyCurrencyPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::PricingRules' | abpLocalization">
      <div class="d-flex justify-content-end gap-2 mb-3">
        <button class="btn btn-primary btn-sm" routerLink="/sales/pricing-rules/new">
          <i class="fa fa-plus me-1"></i>{{ '::NewPricingRule' | abpLocalization }}
        </button>
      </div>
      @if (isLoading) { <app-loading-overlay /> }
      @if (!isLoading && rules.length === 0) {
        <div class="text-center py-5">
          <i class="fa fa-tags fa-3x text-muted mb-3 d-block"></i>
          <p class="text-muted">{{ '::NoPricingRulesYet' | abpLocalization }}</p>
        </div>
      } @else if (!isLoading) {
        <div class="card"><div class="card-body">
          <table class="table table-hover mb-0">
            <thead><tr>
              <th>{{ '::Title' | abpLocalization }}</th>
              <th>{{ '::Type' | abpLocalization }}</th>
              <th>{{ '::ApplyOn' | abpLocalization }}</th>
              <th>{{ '::Priority' | abpLocalization }}</th>
              <th>{{ '::Discount' | abpLocalization }}</th>
              <th>{{ '::Status' | abpLocalization }}</th>
            </tr></thead>
            <tbody>
              @for (r of rules; track r.id) {
                <tr>
                  <td><a [routerLink]="['/sales/pricing-rules', r.id]">{{ r.title }}</a></td>
                  <td><span class="badge bg-info">{{ ['Discount','Rate','Free Item'][r.ruleType ?? 0] }}</span></td>
                  <td>{{ ['Item','Group','Brand','Total'][r.applyOn ?? 0] }}: {{ r.applyOnName ?? '—' }}</td>
                  <td>{{ r.priority }}</td>
                  <td>
                    @if ((r.discountPercentage ?? 0) > 0) {
                      {{ r.discountPercentage }}%
                    } @else if ((r.discountAmount ?? 0) > 0) {
                      {{ r.discountAmount | companyCurrency }}
                    } @else if ((r.rate ?? 0) > 0) {
                      {{ r.rate | companyCurrency }}
                    } @else {
                      —
                    }
                  </td>
                  <td><span class="badge" [class]="r.isDisabled ? 'bg-secondary' : 'bg-success'">{{ (r.isDisabled ? '::Disabled' : '::Active') | abpLocalization }}</span></td>
                </tr>
              }
            </tbody>
          </table>
        </div></div>
      }
      <app-pagination [totalCount]="totalCount" [pageSize]="pageSize" [currentPage]="currentPage" (pageChange)="onPageChange($event)" />
  </abp-page>
  `,
})
export class PricingRuleListComponent implements OnInit {
  private service = inject(PricingRuleService);
  private toaster = inject(ToasterService);
  rules: PricingRuleDto[] = [];
  isLoading = false;
  totalCount = 0;

  currentPage = 0;
  pageSize = 20;

  ngOnInit(): void {
    this.load();
  }

  load(): void {
    this.isLoading = true;
    this.service.getList({ skipCount: this.currentPage * this.pageSize, maxResultCount: this.pageSize })
      .subscribe({
        next: (r) => { this.rules = r.items ?? []; this.totalCount = r.totalCount ?? 0; this.isLoading = false; },
        error: (err: any) => {
          this.isLoading = false;
          this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData'));
        },
      });
  }

  onPageChange(event: PageEvent): void { this.currentPage = event.pageIndex; this.load(); }
}
