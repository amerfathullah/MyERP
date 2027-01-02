import { Component, inject, OnDestroy, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService, ConfirmationService } from '@abp/ng.theme.shared';
import { PaymentOrderService } from '../../proxy/accounting/payment-order.service';
import type { PaymentOrderDto } from '../../proxy/accounting/models';
import { BreadcrumbComponent } from '../../shared/components/breadcrumb/breadcrumb.component';
import { ActivityLogComponent } from '../../shared/components/activity-log/activity-log.component';
import { DocumentConnectionsComponent } from '../../shared/components/document-connections/document-connections.component';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';
import { Subscription } from 'rxjs';

const STATUS_LABELS = ['Draft', 'Submitted', 'Approved', 'Posted', 'Cancelled'];

@Component({
  selector: 'app-payment-order-detail',
  standalone: true,
  imports: [BreadcrumbComponent, ActivityLogComponent, DocumentConnectionsComponent, CommonModule, RouterModule, PageModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::PaymentOrders' | abpLocalization">
      <app-breadcrumb />
      @if (d) {
        <div class="card"><div class="card-body">
          <div class="d-flex justify-content-between align-items-start">
            <h5>{{ d.orderNumber }}</h5>
            <span class="badge" [ngClass]="fulfillmentBadgeClass(d.fulfillmentStatus || statusLabel(d.status))">
              {{ d.fulfillmentStatus || statusLabel(d.status) }}
            </span>
          </div>
          <div class="row mt-3">
            <div class="col-md-3"><strong>{{ '::PostingDate' | abpLocalization }}:</strong> {{ d.postingDate | date:'dd/MM/yyyy' }}</div>
            <div class="col-md-3"><strong>{{ '::Type' | abpLocalization }}:</strong> {{ d.paymentOrderType === 0 ? ('::PaymentRequest' | abpLocalization) : ('::PaymentEntry' | abpLocalization) }}</div>
            @if (d.amendedFromId) {
              <div class="col-md-6">
                <strong>{{ '::AmendedFrom' | abpLocalization }}:</strong>
                <a class="ms-1" [routerLink]="['/accounting/payment-orders', d.amendedFromId]">{{ d.amendedFromId }}</a>
              </div>
            }
          </div>

          <table class="table table-sm mt-3">
            <thead><tr><th>{{ '::ReferenceType' | abpLocalization }}</th><th>{{ '::ReferenceId' | abpLocalization }}</th><th>{{ '::Amount' | abpLocalization }}</th><th>{{ '::ModeOfPayment' | abpLocalization }}</th></tr></thead>
            <tbody>
              @for (r of d.references; track r.id) {
                <tr>
                  <td>{{ r.referenceType }}</td>
                  <td>
                    @if (r.referenceId && referenceRoute(r.referenceType, r.referenceId); as link) {
                      <a [routerLink]="link">{{ r.referenceId }}</a>
                    } @else {
                      {{ r.referenceId }}
                    }
                  </td>
                  <td>{{ r.amount | number:'1.2-2' }}</td>
                  <td>{{ r.modeOfPayment ?? '—' }}</td>
                </tr>
              }
            </tbody>
          </table>

          <div class="mt-3 d-flex gap-2">
            @if (d.status === 0) { <button class="btn btn-sm btn-success" (click)="submit()"><i class="fa fa-check me-1"></i>{{ '::Submit' | abpLocalization }}</button> }
            @if (d.status === 1) {
              @for (supplierId of distinctSuppliers(); track supplierId) {
                <button class="btn btn-sm btn-primary" (click)="makePaymentRecords(supplierId)">
                  <i class="fa fa-file-invoice-dollar me-1"></i>{{ '::MakePaymentRecords' | abpLocalization }}
                </button>
              }
              <button class="btn btn-sm btn-outline-primary" [disabled]="generatingBankFile" (click)="generateBankFile()">
                <i class="fa fa-file-arrow-down me-1"></i>{{ '::GenerateBankFile' | abpLocalization }}
              </button>
              <button class="btn btn-sm btn-outline-danger" (click)="cancel()"><i class="fa fa-ban me-1"></i>{{ '::Cancel' | abpLocalization }}</button>
            }
            @if (d.status === 4) {
              <button class="btn btn-sm btn-outline-success" (click)="amend()"><i class="fa fa-file-circle-plus me-1"></i>{{ '::Amend' | abpLocalization }}</button>
            }
          </div>
        </div></div>

        <div class="mt-3">
          <app-document-connections documentType="PaymentOrder" [documentId]="d.id!" />
          <app-activity-log documentType="PaymentOrder" [documentId]="d.id!" />
        </div>
      }
    </abp-page>
  `,
})
export class PaymentOrderDetailComponent implements OnInit, OnDestroy {
  private routeSub?: Subscription;
  /** Requests for the document on screen. Dropped when the URL moves to another one. */
  private loadSub = new Subscription();
  private route = inject(ActivatedRoute);
  private router = inject(Router);
  private service = inject(PaymentOrderService);
  private toaster = inject(ToasterService);
  private confirmation = inject(ConfirmationService);

  d: PaymentOrderDto | null = null;
  generatingBankFile = false;

  ngOnInit(): void {
    // Amend opens the new order on this same route, which keeps the component.
    this.routeSub = this.route.paramMap.subscribe(() => {
      this.loadSub.unsubscribe();
      this.loadSub = new Subscription();
      this.d = null;
      this.load();
    });
  }

  ngOnDestroy(): void {
    this.routeSub?.unsubscribe();
    this.loadSub.unsubscribe();
  }

  load(): void {
    const id = this.route.snapshot.paramMap.get('id')!;
    this.loadSub.add(this.service.get(id).subscribe({
      next: (r) => this.d = r,
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    }));
  }

  statusLabel(status: number | undefined): string { return STATUS_LABELS[status ?? 0] ?? 'Draft'; }

  fulfillmentBadgeClass(label: string | undefined): string {
    switch (label) {
      case 'Completed': return 'bg-success';
      case 'Partially Paid': return 'bg-warning text-dark';
      case 'Cancelled': return 'bg-danger';
      case 'Draft': return 'bg-secondary';
      default: return 'bg-info';
    }
  }

  referenceRoute(referenceType: string | undefined, referenceId: string | undefined): string[] | null {
    if (!referenceId) return null;
    if (referenceType === 'PaymentRequest') return ['/accounting/payment-requests', referenceId];
    if (referenceType === 'PaymentEntry') return ['/accounting/payments', referenceId];
    return null;
  }

  distinctSuppliers(): string[] {
    const ids = (this.d?.references ?? []).map((r) => r.supplierId).filter((x): x is string => !!x);
    return Array.from(new Set(ids));
  }

  submit(): void {
    const id = this.route.snapshot.paramMap.get('id')!;
    this.service.submit(id).subscribe({
      next: () => { this.toaster.success('::SuccessfullySubmitted'); this.load(); },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::SubmitFailed')),
    });
  }

  cancel(): void {
    const id = this.route.snapshot.paramMap.get('id')!;
    this.confirmation.warn('::AreYouSureToCancel', '::AreYouSure').subscribe((status) => {
      if (status === 'confirm') {
        this.service.cancel(id).subscribe({
          next: () => { this.toaster.success('::SuccessfullyCancelled'); this.load(); },
          error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::CancelFailed')),
        });
      }
    });
  }

  amend(): void {
    const id = this.route.snapshot.paramMap.get('id')!;
    this.service.amend(id).subscribe({
      next: (amended) => {
        this.toaster.success('::DocumentAmended');
        this.router.navigate(['/accounting/payment-orders', amended.id]);
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  generateBankFile(): void {
    const id = this.route.snapshot.paramMap.get('id')!;
    this.generatingBankFile = true;
    this.service.generateBankFile(id).subscribe({
      next: (result) => {
        this.generatingBankFile = false;
        if (!result.fileContent) {
          this.toaster.error('::OperationFailed');
          return;
        }
        const byteArray = Uint8Array.from(atob(result.fileContent), (c) => c.charCodeAt(0));
        const blob = new Blob([byteArray], { type: result.mimeType || 'text/csv' });
        const url = URL.createObjectURL(blob);
        const a = document.createElement('a');
        a.href = url;
        a.download = result.fileName || 'payment-order.csv';
        a.click();
        URL.revokeObjectURL(url);
        this.toaster.success('::SuccessfullyGenerated');
      },
      error: (err: any) => {
        this.generatingBankFile = false;
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      },
    });
  }

  makePaymentRecords(supplierId: string): void {
    const id = this.route.snapshot.paramMap.get('id')!;
    const modeOfPayment = (this.d?.references ?? []).find((r) => r.supplierId === supplierId)?.modeOfPayment ?? undefined;
    this.service.makePaymentRecords(id, { supplierId, modeOfPayment }).subscribe({
      next: () => { this.toaster.success('::JournalEntryCreated'); this.load(); },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }
}
