import { Component, inject, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { RouterModule } from '@angular/router';
import { FormsModule } from '@angular/forms';
import { LocalizationPipe } from '@abp/ng.core';
import { ConfirmationService, Confirmation } from '@abp/ng.theme.shared';
import { BankGuaranteeStore } from '../store/bank-guarantee.store';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { StatusBadgeComponent } from '../../shared/components/status-badge/status-badge.component';
import { PaginationComponent, PageEvent } from '../../shared/components/pagination/pagination.component';
import { BankGuaranteeType } from '../../proxy/accounting/bank-guarantee-type.enum';
import type { BankGuaranteeDto } from '../../proxy/accounting/models';

@Component({
  selector: 'app-bank-guarantee-list',
  standalone: true,
  imports: [CommonModule, RouterModule, FormsModule, LocalizationPipe, StatusBadgeComponent, PaginationComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <div class="card">
      <div class="card-header d-flex justify-content-between align-items-center">
        <h5 class="mb-0">
          <i class="bi bi-shield-check me-2"></i>{{ '::BankGuarantees' | abpLocalization }}
        </h5>
        <a routerLink="new" class="btn btn-primary btn-sm">
          <i class="bi bi-plus-lg me-1"></i>{{ '::NewBankGuarantee' | abpLocalization }}
        </a>
      </div>
      <div class="card-body">
        <div class="row g-2 mb-3">
          <div class="col-md-4">
            <input class="form-control form-control-sm" [placeholder]="'::Search' | abpLocalization"
                   [(ngModel)]="searchTerm" (keyup.enter)="onFilterChange()" />
          </div>
          <div class="col-md-3">
            <select class="form-select form-select-sm" [(ngModel)]="bgTypeFilter" (change)="onFilterChange()">
              <option [ngValue]="null">{{ '::AllTypes' | abpLocalization }}</option>
              <option [ngValue]="BankGuaranteeType.Receiving">{{ '::Receiving' | abpLocalization }}</option>
              <option [ngValue]="BankGuaranteeType.Providing">{{ '::Providing' | abpLocalization }}</option>
            </select>
          </div>
          <div class="col-md-3">
            <select class="form-select form-select-sm" [(ngModel)]="statusFilter" (change)="onFilterChange()">
              <option value="">{{ '::AllStatuses' | abpLocalization }}</option>
              <option value="Draft">Draft</option>
              <option value="Submitted">Submitted</option>
              <option value="Cancelled">Cancelled</option>
            </select>
          </div>
        </div>

        @if (store.isLoading()) {
          <div class="text-center py-4">
            <div class="spinner-border text-primary" role="status">
              <span class="visually-hidden">{{ '::Loading' | abpLocalization }}</span>
            </div>
          </div>
        } @else {
          <div class="table-responsive">
            <table class="table table-hover align-middle">
              <thead class="table-light">
                <tr>
                  <th>{{ '::GuaranteeNumber' | abpLocalization }}</th>
                  <th>{{ '::Type' | abpLocalization }}</th>
                  <th>{{ '::Party' | abpLocalization }}</th>
                  <th>{{ '::Bank' | abpLocalization }}</th>
                  <th class="text-end">{{ '::Amount' | abpLocalization }}</th>
                  <th>{{ '::Validity' | abpLocalization }}</th>
                  <th class="text-center">{{ '::Status' | abpLocalization }}</th>
                  <th class="text-end">{{ '::Actions' | abpLocalization }}</th>
                </tr>
              </thead>
              <tbody>
                @for (bg of store.entities(); track bg.id) {
                  <tr>
                    <td>
                      <a [routerLink]="['/accounting/bank-guarantees', bg.id]" class="fw-semibold text-decoration-none">
                        {{ bg.bankGuaranteeNumber || ('::Draft' | abpLocalization) }}
                      </a>
                      @if (bg.referenceDocName) {
                        <div class="text-muted small">{{ bg.referenceDocName }}</div>
                      }
                    </td>
                    <td>
                      <span class="badge" [ngClass]="bg.bgType === BankGuaranteeType.Receiving ? 'bg-info' : 'bg-primary'">
                        {{ bg.bgType === BankGuaranteeType.Receiving ? ('::Receiving' | abpLocalization) : ('::Providing' | abpLocalization) }}
                      </span>
                    </td>
                    <td>{{ bg.customerName || bg.supplierName || '-' }}</td>
                    <td>{{ bg.bank || '-' }}</td>
                    <td class="text-end fw-medium font-monospace">{{ bg.amount | number:'1.2-2' }}</td>
                    <td>
                      <div>{{ bg.startDate | date:'mediumDate' }}</div>
                      @if (bg.endDate) {
                        <small class="text-muted">to {{ bg.endDate | date:'mediumDate' }}</small>
                      }
                      @if (expiryBadge(bg); as exp) {
                        <div><span class="badge" [class]="exp.cssClass">{{ exp.labelKey | abpLocalization }}</span></div>
                      }
                    </td>
                    <td class="text-center">
                      <app-status-badge [status]="getStatusString(bg.status)" />
                    </td>
                    <td class="text-end">
                      <div class="btn-group btn-group-sm">
                        <a [routerLink]="['/accounting/bank-guarantees', bg.id]" class="btn btn-outline-secondary" [title]="'::View' | abpLocalization">
                          <i class="bi bi-eye"></i>
                        </a>
                        @if (bg.status === 0) {
                          <button class="btn btn-outline-success" (click)="submit(bg.id)" [title]="'::Submit' | abpLocalization">
                            <i class="bi bi-check-lg"></i>
                          </button>
                          <a [routerLink]="[bg.id, 'edit']" class="btn btn-outline-primary" [title]="'::Edit' | abpLocalization">
                            <i class="bi bi-pencil"></i>
                          </a>
                          <button class="btn btn-outline-danger" (click)="delete(bg.id)" [title]="'::Delete' | abpLocalization">
                            <i class="bi bi-trash"></i>
                          </button>
                        }
                        @if (bg.status === 1) {
                          <button class="btn btn-outline-warning" (click)="cancel(bg.id)" [title]="'::Cancel' | abpLocalization">
                            <i class="bi bi-x-circle"></i>
                          </button>
                        }
                      </div>
                    </td>
                  </tr>
                } @empty {
                  <tr>
                    <td colspan="8" class="text-center text-muted py-4">
                      {{ '::NoDataAvailable' | abpLocalization }}
                    </td>
                  </tr>
                }
              </tbody>
            </table>
          </div>

          <app-pagination
            [totalCount]="store.totalCount()"
            [pageSize]="pageSize"
            [currentPage]="pageIndex"
            (pageChange)="onPageChange($event)"
          />
        }
      </div>
    </div>
  `
})
export class BankGuaranteeListComponent implements OnInit {
  protected readonly store = inject(BankGuaranteeStore);
  private readonly confirmation = inject(ConfirmationService);
  private readonly companyContext = inject(CompanyContextService, { optional: true });
  protected readonly BankGuaranteeType = BankGuaranteeType;

  pageIndex = 0;
  pageSize = 10;
  searchTerm = '';
  bgTypeFilter: BankGuaranteeType | null = null;
  statusFilter = '';

  ngOnInit(): void {
    this.loadData();
  }

  onFilterChange(): void {
    this.pageIndex = 0;
    this.loadData();
  }

  loadData(): void {
    const companyId = this.companyContext?.currentCompanyId() || undefined;
    this.store.load({
      companyId,
      bgType: this.bgTypeFilter ?? undefined,
      filter: this.searchTerm || undefined,
      status: this.statusFilter || undefined,
      skipCount: this.pageIndex * this.pageSize,
      maxResultCount: this.pageSize,
    });
  }

  onPageChange(event: PageEvent): void {
    this.pageIndex = event.pageIndex;
    this.pageSize = event.pageSize;
    this.loadData();
  }

  expiryBadge(bg: BankGuaranteeDto): { labelKey: string; cssClass: string } | null {
    if (bg.status !== 1 || !bg.endDate) return null;
    const end = new Date(bg.endDate);
    end.setHours(0, 0, 0, 0);
    const today = new Date();
    today.setHours(0, 0, 0, 0);
    const diffDays = Math.round((end.getTime() - today.getTime()) / (1000 * 60 * 60 * 24));
    if (diffDays < 0) return { labelKey: '::Expired', cssClass: 'bg-danger' };
    if (diffDays <= 30) return { labelKey: '::ExpiringSoon', cssClass: 'bg-warning text-dark' };
    return null;
  }

  submit(id: string): void {
    this.confirmation.warn('::SubmitConfirmationMessage', '::Submit').subscribe((status: Confirmation.Status) => {
      if (status === Confirmation.Status.confirm) {
        this.store.submit(id);
      }
    });
  }

  cancel(id: string): void {
    this.confirmation.warn('::CancelConfirmationMessage', '::Cancel').subscribe((status: Confirmation.Status) => {
      if (status === Confirmation.Status.confirm) {
        this.store.cancel(id);
      }
    });
  }

  delete(id: string): void {
    this.confirmation.warn('::DeleteConfirmationMessage', '::Delete').subscribe((status: Confirmation.Status) => {
      if (status === Confirmation.Status.confirm) {
        this.store.delete(id);
      }
    });
  }

  getStatusString(status: number | undefined): string {
    switch (status) {
      case 0: return 'Draft';
      case 1: return 'Submitted';
      case 4: return 'Cancelled';
      default: return 'Draft';
    }
  }
}
