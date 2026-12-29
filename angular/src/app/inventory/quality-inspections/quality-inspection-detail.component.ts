import { Component, inject, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ActivatedRoute, RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { QualityInspectionDetailService } from '../../shared/services/detail-services';
import { QualityInspectionService } from '../../proxy/inventory/quality-inspection.service';
import type { QualityInspectionDto } from '../../proxy/dtos/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';
import { BreadcrumbComponent } from '../../shared/components/breadcrumb/breadcrumb.component';
import { DocumentConnectionsComponent } from '../../shared/components/document-connections/document-connections.component';
import { ActivityLogComponent } from '../../shared/components/activity-log/activity-log.component';

@Component({
  selector: 'app-qi-detail', standalone: true,
  imports: [
    BreadcrumbComponent, CommonModule, RouterModule, PageModule, LocalizationPipe,
    DocumentConnectionsComponent, ActivityLogComponent,
  ],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::QualityInspections' | abpLocalization">
      <app-breadcrumb />
      @if (d) {
        <div class="card mb-3"><div class="card-body">
          <div class="row g-2 mb-2">
            <div class="col-md-3"><strong>{{ '::Item' | abpLocalization }}:</strong> {{ d.itemName }}</div>
            <div class="col-md-2"><strong>{{ '::InspectionType' | abpLocalization }}:</strong> {{ ['Incoming','Outgoing','In Process'][d.inspectionType ?? 0] }}</div>
            <div class="col-md-2"><strong>{{ '::InspectionDate' | abpLocalization }}:</strong> {{ d.inspectionDate | date:'dd/MM/yyyy' }}</div>
            <div class="col-md-2">
              <span class="badge" [ngClass]="{'bg-success': d.status===1, 'bg-danger': d.status===2, 'bg-secondary': d.status===0}">{{ ['Draft','Accepted','Rejected'][d.status ?? 0] }}</span>
            </div>
            <div class="col-md-3">
              <span class="badge" [ngClass]="{'bg-secondary': d.docStatus===0, 'bg-success': d.docStatus===1, 'bg-dark': d.docStatus===2}">{{ ['Draft','Submitted','Cancelled'][d.docStatus ?? 0] }}</span>
            </div>
          </div>
          <div class="row g-2 small text-muted">
            @if (d.sampleSize !== undefined && d.sampleSize !== null) {
              <div class="col-md-3"><strong>{{ '::SampleSize' | abpLocalization }}:</strong> {{ d.sampleSize }}</div>
            }
            @if (d.batchNo) {
              <div class="col-md-3"><strong>{{ '::BatchNo' | abpLocalization }}:</strong> {{ d.batchNo }}</div>
            }
            @if (d.referenceType && d.referenceId) {
              <div class="col-md-6">
                <strong>{{ '::ReferenceDocument' | abpLocalization }}:</strong>
                @if (getReferenceRoute(); as refRoute) {
                  <a class="ms-1" [routerLink]="refRoute">{{ d.referenceType }}</a>
                } @else {
                  <span class="ms-1">{{ d.referenceType }}</span>
                }
              </div>
            }
            @if (d.remarks) {
              <div class="col-12"><strong>{{ '::Remarks' | abpLocalization }}:</strong> {{ d.remarks }}</div>
            }
          </div>
        </div></div>
        <div class="card mb-3"><div class="card-body">
          <h6>{{ '::Readings' | abpLocalization }}</h6>
          <table class="table table-sm">
            <thead><tr><th>{{ '::Specification' | abpLocalization }}</th><th>{{ '::Expected' | abpLocalization }}</th><th>{{ '::Reading' | abpLocalization }}</th><th>{{ '::Result' | abpLocalization }}</th></tr></thead>
            <tbody>
              @for (r of d.readings ?? []; track r.id) {
                <tr>
                  <td>{{ r.specification }}</td>
                  <td>{{ r.isNumeric ? (r.minValue + ' – ' + r.maxValue) : r.expectedValue }}</td>
                  <td>{{ r.readingValue }}</td>
                  <td><span class="badge" [ngClass]="{'bg-success': r.status===1, 'bg-danger': r.status===2}">{{ ['—','Pass','Fail'][r.status ?? 0] }}</span></td>
                </tr>
              }
            </tbody>
          </table>
        </div></div>

        <div class="d-flex gap-2 mb-3">
          @if (d.docStatus === 0) {
            <button class="btn btn-success btn-sm" [disabled]="acting" (click)="submit()">
              <i class="fa fa-check-double me-1"></i>{{ '::Submit' | abpLocalization }}
            </button>
          }
          @if (d.docStatus === 1) {
            <button class="btn btn-outline-danger btn-sm" [disabled]="acting" (click)="cancel()">
              <i class="fa fa-ban me-1"></i>{{ '::Cancel' | abpLocalization }}
            </button>
          }
        </div>

        <div class="mb-3">
          <app-document-connections documentType="QualityInspection" [documentId]="id" />
        </div>
        <app-activity-log documentType="QualityInspection" [documentId]="id" />
      }
    </abp-page>
  `,
})
export class QualityInspectionDetailComponent implements OnInit {
  private route = inject(ActivatedRoute);
  private service = inject(QualityInspectionDetailService);
  private qiService = inject(QualityInspectionService);
  private confirmation = inject(ConfirmationService);
  private toaster = inject(ToasterService);
  d: QualityInspectionDto | null = null;
  acting = false;
  id = '';

  ngOnInit() {
    this.id = this.route.snapshot.paramMap.get('id')!;
    this.load();
  }

  getReferenceRoute(): string[] | null {
    const type = this.d?.referenceType;
    const refId = this.d?.referenceId;
    if (!type || !refId) return null;
    switch (type) {
      case 'PurchaseReceipt': return ['/purchasing/receipts', refId];
      case 'PurchaseInvoice': return ['/purchasing/invoices', refId];
      case 'DeliveryNote': return ['/sales/deliveries', refId];
      case 'SalesInvoice': return ['/sales/invoices', refId];
      case 'StockEntry': return ['/inventory/stock-entries', refId];
      case 'WorkOrder': return ['/manufacturing/work-orders', refId];
      case 'JobCard': return ['/manufacturing/job-cards', refId];
      default: return null;
    }
  }

  load() {
    this.service.get(this.id).subscribe({
      next: (r) => this.d = r,
      error: (err: any) => this.handleError(err),
    });
  }

  submit() {
    this.acting = true;
    this.qiService.submit(this.id).subscribe({
      next: () => { this.acting = false; this.toaster.success('::SuccessfullySubmitted'); this.load(); },
      error: (err: any) => { this.acting = false; this.handleError(err); }
    });
  }

  cancel() {
    this.confirmation.warn('::CancelConfirmation', '::AreYouSure').subscribe(status => {
      if (status !== Confirmation.Status.confirm) return;
      this.acting = true;
      this.qiService.cancel(this.id).subscribe({
        next: () => { this.acting = false; this.toaster.success('::SuccessfullyCancelled'); this.load(); },
        error: (err: any) => { this.acting = false; this.handleError(err); }
      });
    });
  }

  private handleError(err: any): void {
    this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
  }
}
