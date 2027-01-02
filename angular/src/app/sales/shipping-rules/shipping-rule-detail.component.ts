import { Component, inject, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { BreadcrumbComponent } from '../../shared/components/breadcrumb/breadcrumb.component';
import { ActivityLogComponent } from '../../shared/components/activity-log/activity-log.component';
import { DocumentConnectionsComponent } from '../../shared/components/document-connections/document-connections.component';
import { ShippingRuleService } from '../../proxy/sales/shipping-rule.service';
import type { CalculatedShippingChargeDto, ShippingRuleDto } from '../../proxy/sales/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-shipping-rule-detail',
  standalone: true,
  imports: [CommonModule, FormsModule, RouterModule, PageModule, LocalizationPipe, BreadcrumbComponent, ActivityLogComponent, DocumentConnectionsComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <app-breadcrumb />
    <abp-page [title]="rule?.label ?? ('::ShippingRule' | abpLocalization)">
      @if (isLoading) {
        <div class="text-center py-5"><i class="fa fa-spinner fa-spin fa-2x"></i></div>
      } @else if (rule) {
        <div class="d-flex justify-content-end gap-2 mb-3">
          <a class="btn btn-sm btn-outline-primary" [routerLink]="['/sales/shipping-rules', rule.id, 'edit']">
            <i class="fa fa-edit me-1"></i>{{ '::Edit' | abpLocalization }}
          </a>
          <button class="btn btn-sm" [ngClass]="rule.isEnabled ? 'btn-outline-warning' : 'btn-outline-success'" (click)="toggle()">
            <i class="fa me-1" [ngClass]="rule.isEnabled ? 'fa-pause' : 'fa-play'"></i>
            {{ (rule.isEnabled ? '::Disabled' : '::Enabled') | abpLocalization }}
          </button>
          <button class="btn btn-sm btn-outline-danger" (click)="deleteRule()">
            <i class="fa fa-trash me-1"></i>{{ '::Delete' | abpLocalization }}
          </button>
        </div>

        <div class="row g-3 mb-4">
          <div class="col-md-3">
            <div class="card text-center h-100"><div class="card-body">
              <div class="text-muted small">{{ '::Type' | abpLocalization }}</div>
              <div class="fs-5 fw-bold">{{ rule.ruleType }}</div>
            </div></div>
          </div>
          <div class="col-md-3">
            <div class="card text-center h-100"><div class="card-body">
              <div class="text-muted small">{{ '::CalculationMode' | abpLocalization }}</div>
              <div class="fs-5 fw-bold">{{ rule.calculationMode }}</div>
            </div></div>
          </div>
          <div class="col-md-3">
            <div class="card text-center h-100"><div class="card-body">
              <div class="text-muted small">{{ '::FixedAmount' | abpLocalization }}</div>
              <div class="fs-4 fw-bold">
                @if (rule.calculationMode === 'Fixed') {
                  {{ rule.shippingAmount | number:'1.2-2' }}
                } @else {
                  {{ '::Tiered' | abpLocalization }}
                }
              </div>
            </div></div>
          </div>
          <div class="col-md-3">
            <div class="card text-center h-100"><div class="card-body">
              <div class="text-muted small">{{ '::Status' | abpLocalization }}</div>
              <span class="badge fs-6" [ngClass]="rule.isEnabled ? 'bg-success' : 'bg-secondary'">
                {{ (rule.isEnabled ? '::Active' : '::Disabled') | abpLocalization }}
              </span>
            </div></div>
          </div>
        </div>

        <div class="card mb-4"><div class="card-body">
          <div class="row g-3">
            <div class="col-md-4"><strong>{{ '::Account' | abpLocalization }}:</strong> {{ rule.accountName || rule.accountId || '—' }}</div>
            <div class="col-md-4"><strong>{{ '::CostCenter' | abpLocalization }}:</strong> {{ rule.costCenterName || '—' }}</div>
            <div class="col-md-4"><strong>{{ '::Project' | abpLocalization }}:</strong> {{ rule.projectName || '—' }}</div>
          </div>
        </div></div>

        <div class="card mb-4"><div class="card-header"><h6 class="mb-0">{{ '::Conditions' | abpLocalization }}</h6></div>
          <div class="card-body p-0">
            <table class="table table-hover mb-0">
              <thead><tr><th>{{ '::From' | abpLocalization }}</th><th>{{ '::To' | abpLocalization }}</th><th class="text-end">{{ '::Amount' | abpLocalization }}</th></tr></thead>
              <tbody>
                @for (c of rule.conditions ?? []; track $index) {
                  <tr>
                    <td>{{ c.fromValue | number:'1.2-2' }}</td>
                    <td>{{ (c.toValue ?? 0) > 0 ? (c.toValue | number:'1.2-2') : ('::AnyCatchAll' | abpLocalization) }}</td>
                    <td class="text-end fw-bold">{{ c.shippingAmount | number:'1.2-2' }}</td>
                  </tr>
                }
                @empty {
                  <tr><td colspan="3" class="text-center text-muted py-3">{{ '::FixedAmountNoConditions' | abpLocalization }}</td></tr>
                }
              </tbody>
            </table>
          </div>
        </div>

        <div class="card mb-4">
          <div class="card-header"><h6 class="mb-0">{{ '::CountryRestrictions' | abpLocalization }}</h6></div>
          <div class="card-body">
            @if (rule.countries?.length) {
              @for (c of rule.countries; track c) {
                <span class="badge bg-light text-dark border me-1 mb-1">{{ c }}</span>
              }
            } @else {
              <span class="text-muted small">{{ '::Global' | abpLocalization }}</span>
            }
          </div>
        </div>

        <div class="card mb-4">
          <div class="card-header"><h6 class="mb-0">{{ '::ShippingRuleCalculator' | abpLocalization }}</h6></div>
          <div class="card-body">
            <div class="row g-2 align-items-end">
              <div class="col-md-3">
                <label class="form-label small">{{ '::TestValue' | abpLocalization }}</label>
                <input type="number" class="form-control form-control-sm" min="0" step="0.01" [(ngModel)]="testValue">
              </div>
              <div class="col-md-2">
                <label class="form-label small">{{ '::CountryCode' | abpLocalization }}</label>
                <input type="text" class="form-control form-control-sm" maxlength="3" [(ngModel)]="testCountry" placeholder="MY">
              </div>
              <div class="col-md-2">
                <label class="form-label small">{{ '::ConversionRate' | abpLocalization }}</label>
                <input type="number" class="form-control form-control-sm" min="0.0001" step="0.01" [(ngModel)]="testConversionRate">
              </div>
              <div class="col-md-3">
                <button type="button" class="btn btn-sm btn-primary" (click)="runCalculation()" [disabled]="calculating">
                  <i class="fa fa-calculator me-1"></i>{{ '::CalculateShipping' | abpLocalization }}
                </button>
              </div>
            </div>
            @if (calcResult) {
              <div class="alert mt-3 mb-0" [ngClass]="calcResult.applied ? 'alert-success' : 'alert-warning'">
                <strong>{{ '::CalculatedCharge' | abpLocalization }}:</strong>
                {{ calcResult.documentCurrencyAmount | number:'1.2-2' }}
                @if ((calcResult.conversionRate ?? 1) !== 1) {
                  <span class="ms-2 small text-muted">(Base: {{ calcResult.companyCurrencyAmount | number:'1.2-2' }})</span>
                }
                <span class="badge bg-light text-dark border ms-2">{{ calcResult.category }}</span>
              </div>
            }
          </div>
        </div>

        <app-document-connections documentType="ShippingRule" [documentId]="rule.id!" />
        <app-activity-log documentType="ShippingRule" [documentId]="rule.id!" />
      }
    </abp-page>
  `
})
export class ShippingRuleDetailComponent implements OnInit {
  private service = inject(ShippingRuleService);
  private route = inject(ActivatedRoute);
  private router = inject(Router, { optional: true });
  private toaster = inject(ToasterService);
  private confirmation = inject(ConfirmationService, { optional: true });

  rule: ShippingRuleDto | null = null;
  isLoading = false;
  calculating = false;
  testValue = 100;
  testCountry = '';
  testConversionRate = 1;
  calcResult: CalculatedShippingChargeDto | null = null;

  ngOnInit() {
    const id = this.route.snapshot.paramMap.get('id');
    if (id) {
      this.load(id);
    }
  }

  private load(id: string) {
    this.isLoading = true;
    this.service.get(id).subscribe({
      next: r => { this.rule = r; this.isLoading = false; },
      error: (err: any) => {
        this.isLoading = false;
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      }
    });
  }

  toggle() {
    if (!this.rule?.id) return;
    this.service.toggle(this.rule.id, !this.rule.isEnabled).subscribe({
      next: updated => {
        this.rule = updated;
        this.toaster.success(updated.isEnabled ? '::RuleActivated' : '::RuleDeactivated');
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::ToggleFailed')),
    });
  }

  deleteRule() {
    if (!this.rule?.id) return;
    const id = this.rule.id;
    const executeDelete = () => {
      this.service.delete(id).subscribe({
        next: () => {
          this.toaster.success('::SuccessfullyDeleted');
          this.router?.navigate(['/sales/shipping-rules']);
        },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
    };

    if (this.confirmation) {
      this.confirmation.warn('::ConfirmDeleteShippingRule', '::AreYouSure').subscribe(status => {
        if (status === Confirmation.Status.confirm) executeDelete();
      });
    } else {
      executeDelete();
    }
  }

  runCalculation() {
    if (!this.rule?.id) return;
    this.calculating = true;
    this.service.calculateDetail({
      ruleId: this.rule.id,
      value: Number(this.testValue) || 0,
      countryCode: this.testCountry.trim() ? this.testCountry.trim().toUpperCase() : null,
      conversionRate: Number(this.testConversionRate) || 1,
    }).subscribe({
      next: res => {
        this.calcResult = res;
        this.calculating = false;
      },
      error: (err: any) => {
        this.calculating = false;
        this.calcResult = null;
        this.toaster.error(extractAbpErrorMessage(err, '::CalculationFailed'));
      },
    });
  }
}
