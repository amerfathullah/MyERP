import { Component, inject, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ActivatedRoute, RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { BreadcrumbComponent } from '../../shared/components/breadcrumb/breadcrumb.component';
import { getDocumentStatusLabel, StatusBadgeComponent } from '../../shared/components/status-badge/status-badge.component';
import { BlanketOrderService } from '../../proxy/sales/blanket-order.service';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-blanket-order-detail',
  standalone: true,
  imports: [CommonModule, RouterModule, PageModule, LocalizationPipe, BreadcrumbComponent, StatusBadgeComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <app-breadcrumb />
    <abp-page [title]="order?.orderNumber ?? ('::BlanketOrder' | abpLocalization)">
      @if (isLoading) {
        <div class="text-center py-5"><i class="fa fa-spinner fa-spin fa-2x"></i></div>
      } @else if (order) {
        <div class="d-flex justify-content-between align-items-center mb-3">
          <div class="btn-group">
            @if (order.status === 0) {
              <button class="btn btn-primary" (click)="submit()">
                <i class="fa fa-check me-1"></i>{{ '::Submit' | abpLocalization }}
              </button>
            }
            @if (order.status === 1) {
              <button class="btn btn-warning" (click)="close()">
                <i class="fa fa-lock me-1"></i>{{ '::Close' | abpLocalization }}
              </button>
              <button class="btn btn-outline-danger" (click)="cancel()">
                <i class="fa fa-ban me-1"></i>{{ '::Cancel' | abpLocalization }}
              </button>
            }
            @if (order.status === 14) {
              <button class="btn btn-info text-white" (click)="reopen()">
                <i class="fa fa-unlock me-1"></i>{{ '::Reopen' | abpLocalization }}
              </button>
            }
          </div>
        </div>

        <div class="row g-3 mb-4">
          <div class="col-md-2">
            <div class="card text-center h-100"><div class="card-body">
              <div class="text-muted small">{{ '::Status' | abpLocalization }}</div>
              <app-status-badge [status]="getStatusLabel(order.status)" />
            </div></div>
          </div>
          <div class="col-md-2">
            <div class="card text-center h-100"><div class="card-body">
              <div class="text-muted small">{{ '::OrderType' | abpLocalization }}</div>
              <div class="fs-5 fw-bold">{{ order.orderType }}</div>
            </div></div>
          </div>
          <div class="col-md-2">
            <div class="card text-center h-100"><div class="card-body">
              <div class="text-muted small">{{ '::From' | abpLocalization }}</div>
              <div>{{ order.fromDate | date:'dd/MM/yyyy' }}</div>
            </div></div>
          </div>
          <div class="col-md-2">
            <div class="card text-center h-100"><div class="card-body">
              <div class="text-muted small">{{ '::To' | abpLocalization }}</div>
              <div>{{ order.toDate | date:'dd/MM/yyyy' }}</div>
            </div></div>
          </div>
          <div class="col-md-2">
            <div class="card text-center h-100"><div class="card-body">
              <div class="text-muted small">{{ '::Currency' | abpLocalization }}</div>
              <div class="fs-5 fw-bold">{{ order.currency || 'MYR' }}</div>
            </div></div>
          </div>
          <div class="col-md-2">
            <div class="card text-center h-100"><div class="card-body">
              <div class="text-muted small">{{ '::ExchangeRate' | abpLocalization }}</div>
              <div class="fs-5 fw-bold">{{ (order.exchangeRate ?? 1) | number:'1.2-4' }}</div>
            </div></div>
          </div>
        </div>

        <div class="card"><div class="card-header"><h6 class="mb-0">{{ '::Items' | abpLocalization }}</h6></div>
          <div class="card-body p-0">
            <table class="table table-hover mb-0">
              <thead><tr>
                <th>{{ '::Item' | abpLocalization }}</th>
                <th>{{ '::UoM' | abpLocalization }}</th>
                <th class="text-end">{{ '::Qty' | abpLocalization }}</th>
                <th class="text-end">{{ '::Rate' | abpLocalization }}</th>
                <th class="text-end">{{ '::Ordered' | abpLocalization }}</th>
                <th class="text-end">{{ '::RemainingCapitalized' | abpLocalization }}</th>
                <th class="text-center">{{ '::Status' | abpLocalization }}</th>
                <th class="text-end">{{ '::Actions' | abpLocalization }}</th>
              </tr></thead>
              <tbody>
                @for (item of order.items; track item.id ?? $index) {
                  <tr [class.table-light]="item.isClosed">
                    <td>{{ item.itemName ?? item.itemId }}</td>
                    <td>{{ item.stockUom || '—' }}</td>
                    <td class="text-end">{{ item.qty | number:'1.0-2' }}</td>
                    <td class="text-end">{{ item.rate | number:'1.2-2' }}</td>
                    <td class="text-end">{{ item.orderedQty | number:'1.0-2' }}</td>
                    <td class="text-end fw-bold" [class.text-danger]="(item.remainingQty ?? (item.qty - (item.orderedQty ?? 0))) <= 0">
                      {{ (item.remainingQty ?? (item.qty - (item.orderedQty ?? 0))) | number:'1.0-2' }}
                    </td>
                    <td class="text-center">
                      @if (item.isClosed) {
                        <span class="badge bg-secondary">{{ '::Closed' | abpLocalization }}</span>
                      } @else {
                        <span class="badge bg-success">{{ '::Open' | abpLocalization }}</span>
                      }
                    </td>
                    <td class="text-end">
                      @if (!item.isClosed && order.status === 1) {
                        <button class="btn btn-sm btn-outline-warning" (click)="closeItem(item.id)">
                          <i class="fa fa-lock me-1"></i>{{ '::Close' | abpLocalization }}
                        </button>
                      }
                      @if (item.isClosed && (order.status === 1 || order.status === 14)) {
                        <button class="btn btn-sm btn-outline-info" (click)="reopenItem(item.id)">
                          <i class="fa fa-unlock me-1"></i>{{ '::Reopen' | abpLocalization }}
                        </button>
                      }
                    </td>
                  </tr>
                }
              </tbody>
            </table>
          </div>
        </div>
      }
    </abp-page>
  `
})
export class BlanketOrderDetailComponent implements OnInit {
  private service = inject(BlanketOrderService);
  private route = inject(ActivatedRoute);
  private toaster = inject(ToasterService);
  private confirmation = inject(ConfirmationService);
  order: any = null;
  isLoading = false;

  ngOnInit() {
    const id = this.route.snapshot.paramMap.get('id');
    if (id) {
      this.isLoading = true;
      this.service.get(id).subscribe({
        next: o => { this.order = o; this.isLoading = false; },
        error: (err: any) => { this.isLoading = false; this.handleError(err); }
      });
    }
  }

  submit() {
    if (!this.order?.id) return;
    this.service.submit(this.order.id).subscribe({
      next: o => this.order = o,
      error: (err: any) => this.handleError(err),
    });
  }

  close() {
    if (!this.order?.id) return;
    const orderId = this.order.id;
    this.confirmation.warn('::CloseConfirmation', '::AreYouSure').subscribe((status) => {
      if (status !== Confirmation.Status.confirm) return;
      this.service.close(orderId).subscribe({
        next: o => this.order = o,
        error: (err: any) => this.handleError(err),
      });
    });
  }

  reopen() {
    if (!this.order?.id) return;
    this.service.reopen(this.order.id).subscribe({
      next: o => this.order = o,
      error: (err: any) => this.handleError(err),
    });
  }

  cancel() {
    if (!this.order?.id) return;
    const orderId = this.order.id;
    this.confirmation.warn('::CancelConfirmation', '::AreYouSure').subscribe((status) => {
      if (status !== Confirmation.Status.confirm) return;
      this.service.cancel(orderId).subscribe({
        next: o => this.order = o,
        error: (err: any) => this.handleError(err),
      });
    });
  }

  closeItem(itemId: string) {
    if (!this.order?.id || !itemId) return;
    this.service.closeItem(this.order.id, itemId).subscribe({
      next: o => this.order = o,
      error: (err: any) => this.handleError(err),
    });
  }

  reopenItem(itemId: string) {
    if (!this.order?.id || !itemId) return;
    this.service.reopenItem(this.order.id, itemId).subscribe({
      next: o => this.order = o,
      error: (err: any) => this.handleError(err),
    });
  }

  getStatusLabel(status?: number): string {
    return getDocumentStatusLabel(status, 'Active');
  }

  private handleError(err: any): void {
    this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
  }
}
