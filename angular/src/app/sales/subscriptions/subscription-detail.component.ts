import { Component, inject, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ActivatedRoute, RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe, LocalizationService } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { SubscriptionService } from '../../proxy/sales/subscription.service';
import type { SubscriptionDto } from '../../proxy/sales/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

import { BreadcrumbComponent } from '../../shared/components/breadcrumb/breadcrumb.component';
import { ActivityLogComponent } from '../../shared/components/activity-log/activity-log.component';

@Component({
  selector: 'app-subscription-detail', standalone: true,
  imports: [BreadcrumbComponent, CommonModule, RouterModule, PageModule, LocalizationPipe, ActivityLogComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::Subscriptions' | abpLocalization">
  <app-breadcrumb />
      @if (d) {
        <div class="card mb-3"><div class="card-body">
          <div class="row">
            <div class="col-md-3"><strong>{{ '::SubscriptionNumber' | abpLocalization }}:</strong> {{ d.subscriptionNumber ?? '—' }}</div>
            <div class="col-md-3"><strong>{{ '::Party' | abpLocalization }}:</strong> {{ d.partyName ?? '—' }}</div>
            <div class="col-md-3"><strong>{{ '::BillingInterval' | abpLocalization }}:</strong> {{ d.billingInterval }}</div>
            <div class="col-md-3"><span class="badge" [ngClass]="statusClass(d.status)">{{ statusLabel(d.status) }}</span></div>
          </div>
          <div class="row mt-2">
            <div class="col-md-3"><strong>{{ '::StartDate' | abpLocalization }}:</strong> {{ d.startDate | date:'dd/MM/yyyy' }}</div>
            <div class="col-md-3">@if (d.endDate) { <strong>{{ '::EndDate' | abpLocalization }}:</strong> {{ d.endDate | date:'dd/MM/yyyy' }} }</div>
            <div class="col-md-3"><strong>{{ '::CurrentPeriod' | abpLocalization }}:</strong> {{ d.currentInvoiceStart | date:'dd/MM' }} – {{ d.currentInvoiceEnd | date:'dd/MM/yyyy' }}</div>
            <div class="col-md-3"><strong>{{ '::Amount' | abpLocalization }}:</strong> <span class="fw-bold">{{ d.totalPerInterval | number:'1.2-2' }}</span></div>
          </div>
          @if (d.status === 0) {
            <div class="mt-3 d-flex gap-2">
              <button class="btn btn-sm btn-success" (click)="generateInvoice()"><i class="fa fa-file-invoice me-1"></i>{{ '::GenerateInvoice' | abpLocalization }}</button>
              <button class="btn btn-sm btn-outline-success" (click)="generateCatchUpInvoices()"><i class="fa fa-layer-group me-1"></i>{{ '::GenerateCatchUpInvoices' | abpLocalization }}</button>
              <button class="btn btn-sm btn-primary" (click)="advancePeriod()"><i class="fa fa-forward me-1"></i>Advance Period</button>
              <button class="btn btn-sm btn-danger" (click)="cancel()"><i class="fa fa-times me-1"></i>{{ '::Cancel' | abpLocalization }}</button>
            </div>
          }
        </div></div>
        @if ((d.plans ?? []).length > 0) {
          <div class="card"><div class="card-body">
            <h6>{{ '::Plans' | abpLocalization }}</h6>
            <table class="table table-sm">
              <thead><tr><th>{{ '::Item' | abpLocalization }}</th><th class="text-end">{{ '::Quantity' | abpLocalization }}</th><th class="text-end">{{ '::Rate' | abpLocalization }}</th><th class="text-end">{{ '::Amount' | abpLocalization }}</th></tr></thead>
              <tbody>
                @for (p of d.plans; track p.id) {
                  <tr><td>{{ p.itemName ?? '—' }}</td><td class="text-end">{{ p.qty }}</td><td class="text-end">{{ p.rate | number:'1.2-2' }}</td><td class="text-end fw-bold">{{ ((p.qty ?? 0) * (p.rate ?? 0)) | number:'1.2-2' }}</td></tr>
                }
              </tbody>
            </table>
          </div></div>
        }
        <app-activity-log documentType="Subscription" [documentId]="d.id!" />
      }
    </abp-page>
  `,
})
export class SubscriptionDetailComponent implements OnInit {
  private route = inject(ActivatedRoute);
  private service = inject(SubscriptionService);
  private toaster = inject(ToasterService);
  private confirmation = inject(ConfirmationService);
  private localization = inject(LocalizationService);
  d: SubscriptionDto | null = null;
  l = (key: string) => this.localization.instant(key);

  ngOnInit() { this.load(); }

  load() {
    const id = this.route.snapshot.paramMap.get('id')!;
    this.service.get(id).subscribe({ next: (r) => this.d = r, error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')) });
  }

  advancePeriod() {
    const id = this.route.snapshot.paramMap.get('id')!;
    this.service.advancePeriod(id).subscribe({ next: () => this.load(), error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')) });
  }

  cancel() {
    const id = this.route.snapshot.paramMap.get('id')!;
    this.confirmation.warn('::CancelConfirmation', '::AreYouSure').subscribe((status) => {
      if (status !== Confirmation.Status.confirm) return;
      this.service.cancel(id).subscribe({
        next: (result: SubscriptionDto) => {
          this.load();
          const finalInvoice = result?.finalProratedInvoice;
          if (finalInvoice) {
            this.toaster.success(
              this.l('::FinalProratedInvoiceCreated') + `: ${finalInvoice.invoiceNumber} (${finalInvoice.grandTotal})`);
          } else {
            this.toaster.success(this.l('::SuccessfullyCancelled'));
          }
        },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, this.l('::OperationFailed'))),
      });
    });
  }

  generateInvoice() {
    const id = this.route.snapshot.paramMap.get('id')!;
    this.service.generateInvoice(id).subscribe({
      next: (result: any) => {
        this.load();
        this.toaster.success(this.l('::InvoiceCreated') + `: ${result.invoiceNumber} (${result.grandTotal})`);
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, this.l('::OperationFailed'))),
    });
  }

  generateCatchUpInvoices() {
    const id = this.route.snapshot.paramMap.get('id')!;
    this.service.generateCatchUpInvoices(id).subscribe({
      next: (results: any[]) => {
        this.load();
        if (results?.length) {
          this.toaster.success(this.l('::CatchUpInvoicesGenerated').replace('{0}', String(results.length)));
        } else {
          this.toaster.info(this.l('::NoCatchUpInvoicesNeeded'));
        }
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, this.l('::OperationFailed'))),
    });
  }

  statusLabel(s: number | undefined) { return ['Active', 'Past Due', 'Unpaid', 'Cancelled', 'Completed'][s ?? 0]; }
  statusClass(s: number | undefined) { return ['bg-success', 'bg-warning', 'bg-danger', 'bg-secondary', 'bg-info'][s ?? 0]; }
}
