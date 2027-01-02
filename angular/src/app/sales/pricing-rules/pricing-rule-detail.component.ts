import { Component, inject, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ActivatedRoute, RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { ToasterService } from '@abp/ng.theme.shared';
import { LocalizationPipe } from '@abp/ng.core';
import { BreadcrumbComponent } from '../../shared/components/breadcrumb/breadcrumb.component';
import { ActivityLogComponent } from '../../shared/components/activity-log/activity-log.component';
import { DocumentConnectionsComponent } from '../../shared/components/document-connections/document-connections.component';
import { PricingRuleService } from '../../proxy/sales/pricing-rule.service';
import type { PricingRuleDto } from '../../proxy/sales/models';
import { CompanyCurrencyPipe } from '../../shared/pipes/company-currency.pipe';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

const APPLY_ON_LABELS: Record<number, string> = {
  0: 'Item Code',
  1: 'Item Group',
  2: 'Brand',
  3: 'Transaction Total',
};

const RULE_TYPE_LABELS: Record<number, string> = {
  0: 'Discount',
  1: 'Rate',
  2: 'Free Item',
};

@Component({
  selector: 'app-pricing-rule-detail',
  standalone: true,
  imports: [CommonModule, RouterModule, PageModule, BreadcrumbComponent, ActivityLogComponent, DocumentConnectionsComponent, LocalizationPipe, CompanyCurrencyPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <app-breadcrumb />
    <abp-page [title]="rule?.title ?? ('::PricingRule' | abpLocalization)">
      @if (isLoading) {
        <div class="text-center py-5"><i class="fa fa-spinner fa-spin fa-2x"></i></div>
      } @else if (rule) {
        <div class="row g-3 mb-4">
          <div class="col-md-3">
            <div class="card text-center h-100"><div class="card-body">
              <div class="text-muted small">{{ '::ApplyOn' | abpLocalization }}</div>
              <div class="fs-5 fw-bold">{{ applyOnLabel(rule.applyOn) }}</div>
            </div></div>
          </div>
          <div class="col-md-3">
            <div class="card text-center h-100"><div class="card-body">
              <div class="text-muted small">{{ '::RuleType' | abpLocalization }}</div>
              <div class="fs-5 fw-bold">{{ ruleTypeLabel(rule.ruleType) }}</div>
            </div></div>
          </div>
          <div class="col-md-3">
            <div class="card text-center h-100"><div class="card-body">
              <div class="text-muted small">{{ '::DiscountOrRate' | abpLocalization }}</div>
              <div class="fs-4 fw-bold text-primary">
                @if (rule.ruleType === 0) {
                  {{ (rule.discountPercentage ?? 0) > 0 ? (rule.discountPercentage + '%') : (rule.discountAmount | companyCurrency) }}
                } @else if (rule.ruleType === 1) {
                  {{ rule.rate | companyCurrency }}
                } @else {
                  {{ '::FreeItem' | abpLocalization }}
                }
              </div>
            </div></div>
          </div>
          <div class="col-md-3">
            <div class="card text-center h-100"><div class="card-body">
              <div class="text-muted small">{{ '::Priority' | abpLocalization }}</div>
              <div class="fs-4 fw-bold">{{ rule.priority }}</div>
              <span class="badge" [class]="!rule.isDisabled ? 'bg-success' : 'bg-secondary'">
                {{ (!rule.isDisabled ? '::Active' : '::Disabled') | abpLocalization }}
              </span>
            </div></div>
          </div>
        </div>

        <div class="card mb-4"><div class="card-header"><h6 class="mb-0">{{ '::Configuration' | abpLocalization }}</h6></div>
          <div class="card-body">
            <div class="row g-3">
              <div class="col-md-6">
                <dl class="mb-0">
                  <dt>{{ '::ApplicableFor' | abpLocalization }}</dt>
                  <dd>{{ rule.applicableFor ?? ('::Both' | abpLocalization) }}</dd>
                  @if ((rule.minQty ?? 0) > 0) { <dt>{{ '::MinQty' | abpLocalization }}</dt><dd>{{ rule.minQty }}</dd> }
                  @if ((rule.maxQty ?? 0) > 0) { <dt>{{ '::MaxQty' | abpLocalization }}</dt><dd>{{ rule.maxQty }}</dd> }
                  @if ((rule.minAmount ?? 0) > 0) { <dt>{{ '::MinAmount' | abpLocalization }}</dt><dd>{{ rule.minAmount | companyCurrency }}</dd> }
                  @if ((rule.maxAmount ?? 0) > 0) { <dt>{{ '::MaxAmount' | abpLocalization }}</dt><dd>{{ rule.maxAmount | companyCurrency }}</dd> }
                </dl>
              </div>
              <div class="col-md-6">
                <dl class="mb-0">
                  @if (rule.validFrom) { <dt>{{ '::ValidFrom' | abpLocalization }}</dt><dd>{{ rule.validFrom | date:'dd/MM/yyyy' }}</dd> }
                  @if (rule.validUpto) { <dt>{{ '::ValidUntil' | abpLocalization }}</dt><dd>{{ rule.validUpto | date:'dd/MM/yyyy' }}</dd> }
                  @if (rule.applyOnName) { <dt>{{ applyOnLabel(rule.applyOn) }}</dt><dd>{{ rule.applyOnName }}</dd> }
                  @if (rule.campaign) { <dt>{{ '::Campaign' | abpLocalization }}</dt><dd>{{ rule.campaign }}</dd> }
                </dl>
              </div>
            </div>
          </div>
        </div>

        <app-document-connections documentType="PricingRule" [documentId]="rule.id!" />
        <app-activity-log documentType="PricingRule" [documentId]="rule.id!" />
      }
    </abp-page>
  `
})
export class PricingRuleDetailComponent implements OnInit {
  private service = inject(PricingRuleService);
  private route = inject(ActivatedRoute);
  private toaster = inject(ToasterService);
  rule: PricingRuleDto | null = null;
  isLoading = false;

  applyOnLabel(val?: number): string {
    return val !== undefined ? (APPLY_ON_LABELS[val] ?? String(val)) : '—';
  }

  ruleTypeLabel(val?: number): string {
    return val !== undefined ? (RULE_TYPE_LABELS[val] ?? String(val)) : '—';
  }

  ngOnInit() {
    const id = this.route.snapshot.paramMap.get('id');
    if (id) {
      this.isLoading = true;
      this.service.get(id).subscribe({
        next: r => { this.rule = r; this.isLoading = false; },
        error: (err: any) => {
          this.isLoading = false;
          this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
        }
      });
    }
  }
}
