import { Component, inject, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { ShippingRuleService } from '../../proxy/sales/shipping-rule.service';
import type { GetShippingRuleListDto, ShippingRuleDto } from '../../proxy/sales/models';
import { PaginationComponent, type PageEvent } from '../../shared/components/pagination/pagination.component';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-shipping-rule-list',
  standalone: true,
  imports: [PaginationComponent, CommonModule, FormsModule, RouterModule, PageModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::ShippingRules' | abpLocalization">
      <div class="d-flex justify-content-between align-items-center flex-wrap gap-2 mb-3">
        <div class="d-flex gap-2 flex-wrap">
          <input type="text" class="form-control form-control-sm" style="width:220px"
            [(ngModel)]="searchTerm" (keyup.enter)="onFilterChange()" [placeholder]="'::Placeholder:Search' | abpLocalization">
          <select class="form-select form-select-sm" style="width:140px" [(ngModel)]="ruleTypeFilter" (ngModelChange)="onFilterChange()">
            <option value="">{{ '::AllTypes' | abpLocalization }}</option>
            <option value="0">{{ '::Selling' | abpLocalization }}</option>
            <option value="1">{{ '::Buying' | abpLocalization }}</option>
          </select>
          <select class="form-select form-select-sm" style="width:140px" [(ngModel)]="enabledFilter" (ngModelChange)="onFilterChange()">
            <option value="">{{ '::AllStatuses' | abpLocalization }}</option>
            <option value="true">{{ '::Active' | abpLocalization }}</option>
            <option value="false">{{ '::Disabled' | abpLocalization }}</option>
          </select>
        </div>
        <button class="btn btn-primary btn-sm" routerLink="/sales/shipping-rules/new">
          <i class="fa fa-plus me-1"></i>{{ '::NewShippingRule' | abpLocalization }}
        </button>
      </div>
      @if (isLoading) {
        <div class="text-center py-5"><i class="fa fa-spinner fa-spin fa-2x"></i></div>
      }
      @if (!isLoading && rules.length === 0) {
        <div class="text-center py-5">
          <i class="fa fa-truck fa-3x text-muted mb-3 d-block"></i>
          <p class="text-muted">{{ '::NoShippingRulesYet' | abpLocalization }}</p>
        </div>
      } @else if (!isLoading) {
        <div class="card"><div class="card-body p-0">
          <table class="table table-hover align-middle mb-0">
            <thead><tr>
              <th>{{ '::Label' | abpLocalization }}</th>
              <th>{{ '::Type' | abpLocalization }}</th>
              <th>{{ '::Mode' | abpLocalization }}</th>
              <th>{{ '::Account' | abpLocalization }}</th>
              <th class="text-end">{{ '::Amount' | abpLocalization }}</th>
              <th>{{ '::Countries' | abpLocalization }}</th>
              <th>{{ '::Status' | abpLocalization }}</th>
              <th class="text-end">{{ '::Actions' | abpLocalization }}</th>
            </tr></thead>
            <tbody>
              @for (r of rules; track r.id) {
                <tr>
                  <td><a [routerLink]="['/sales/shipping-rules', r.id]" class="fw-semibold text-decoration-none">{{ r.label }}</a></td>
                  <td><span class="badge bg-info text-dark">{{ r.ruleType }}</span></td>
                  <td>{{ r.calculationMode }}</td>
                  <td class="small text-muted">{{ r.accountName || '—' }}</td>
                  <td class="text-end fw-bold">
                    @if (r.calculationMode === 'Fixed') {
                      {{ r.shippingAmount | number:'1.2-2' }}
                    } @else {
                      {{ '::Tiered' | abpLocalization }}
                    }
                  </td>
                  <td>{{ r.countries?.length ? r.countries!.join(', ') : ('::Global' | abpLocalization) }}</td>
                  <td>
                    <span class="badge" [ngClass]="r.isEnabled ? 'bg-success' : 'bg-secondary'">
                      {{ (r.isEnabled ? '::Active' : '::Disabled') | abpLocalization }}
                    </span>
                  </td>
                  <td class="text-end text-nowrap">
                    <a class="btn btn-sm btn-outline-primary me-1" [routerLink]="['/sales/shipping-rules', r.id, 'edit']">
                      <i class="fa fa-edit"></i>
                    </a>
                    <button class="btn btn-sm me-1" [ngClass]="r.isEnabled ? 'btn-outline-warning' : 'btn-outline-success'"
                      (click)="toggleRule(r)">
                      <i class="fa" [ngClass]="r.isEnabled ? 'fa-pause' : 'fa-play'"></i>
                    </button>
                    <button class="btn btn-sm btn-outline-danger" (click)="deleteRule(r)">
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
export class ShippingRuleListComponent implements OnInit {
  private shippingRuleService = inject(ShippingRuleService);
  private toaster = inject(ToasterService);
  private companyContext = inject(CompanyContextService, { optional: true });
  private confirmation = inject(ConfirmationService, { optional: true });

  rules: ShippingRuleDto[] = [];
  isLoading = false;
  searchTerm = '';
  ruleTypeFilter = '';
  enabledFilter = '';
  totalCount = 0;
  pageSize = 20;
  currentPage = 0;

  ngOnInit() { this.loadData(); }

  onFilterChange() {
    this.currentPage = 0;
    this.loadData();
  }

  loadData() {
    this.isLoading = true;
    const params: GetShippingRuleListDto = {
      skipCount: this.currentPage * this.pageSize,
      maxResultCount: this.pageSize,
      sorting: '',
    };
    const companyId = this.companyContext?.currentCompanyId();
    if (companyId) params.companyId = companyId;
    if (this.searchTerm) params.filter = this.searchTerm;
    if (this.ruleTypeFilter !== '') params.ruleType = Number(this.ruleTypeFilter);
    if (this.enabledFilter !== '') params.isEnabled = this.enabledFilter === 'true';

    this.shippingRuleService.getList(params).subscribe({
      next: res => { this.rules = res.items ?? []; this.totalCount = res.totalCount ?? 0; this.isLoading = false; },
      error: (err: any) => { this.isLoading = false; this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')); },
    });
  }

  toggleRule(rule: ShippingRuleDto) {
    if (!rule.id) return;
    this.shippingRuleService.toggle(rule.id, !rule.isEnabled).subscribe({
      next: () => { rule.isEnabled = !rule.isEnabled; },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  deleteRule(rule: ShippingRuleDto) {
    if (!rule.id) return;
    const id = rule.id;
    const executeDelete = () => {
      this.shippingRuleService.delete(id).subscribe({
        next: () => {
          this.toaster.success('::SuccessfullyDeleted');
          this.loadData();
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

  onPageChange(e: PageEvent) { this.currentPage = e.pageIndex; this.loadData(); }
}
