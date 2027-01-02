import { Component, inject, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ActivatedRoute, RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe, LocalizationService } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { SubscriptionService } from '../../proxy/sales/subscription.service';
import type { SubscriptionDto, SubscriptionInvoiceListItemDto } from '../../proxy/sales/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

import { BreadcrumbComponent } from '../../shared/components/breadcrumb/breadcrumb.component';
import { ActivityLogComponent } from '../../shared/components/activity-log/activity-log.component';
import { DocumentConnectionsComponent } from '../../shared/components/document-connections/document-connections.component';

@Component({
  selector: 'app-subscription-detail', standalone: true,
  imports: [BreadcrumbComponent, CommonModule, RouterModule, PageModule, LocalizationPipe, ActivityLogComponent, DocumentConnectionsComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::Subscriptions' | abpLocalization">
      <app-breadcrumb />
      @if (d) {
        <div class="card mb-3"><div class="card-body">
          <div class="row g-2">
            <div class="col-md-3"><strong>{{ '::SubscriptionNumber' | abpLocalization }}:</strong> {{ d.subscriptionNumber ?? '—' }}</div>
            <div class="col-md-3">
              <strong>{{ '::Party' | abpLocalization }}:</strong> {{ d.partyName ?? '—' }}
              <span class="badge bg-light text-dark border ms-1">{{ d.partyType || 'Customer' }}</span>
            </div>
            <div class="col-md-3">
              <strong>{{ '::BillingInterval' | abpLocalization }}:</strong>
              @if ((d.billingIntervalCount ?? 1) > 1) {
                {{ d.billingIntervalCount }} × {{ d.billingInterval }}
              } @else {
                {{ d.billingInterval }}
              }
            </div>
            <div class="col-md-3">
              <span class="badge me-1" [ngClass]="statusClass(d.status)">{{ statusLabel(d.status) }}</span>
              <span class="badge" [ngClass]="d.isPrepaid ? 'bg-primary' : 'bg-light text-dark border'">
                {{ (d.isPrepaid ? '::Prepaid' : '::Postpaid') | abpLocalization }}
              </span>
            </div>
          </div>

          <div class="row g-2 mt-2">
            <div class="col-md-3"><strong>{{ '::StartDate' | abpLocalization }}:</strong> {{ d.startDate | date:'dd/MM/yyyy' }}</div>
            <div class="col-md-3">
              @if (d.endDate) {
                <strong>{{ '::EndDate' | abpLocalization }}:</strong> {{ d.endDate | date:'dd/MM/yyyy' }}
              }
            </div>
            <div class="col-md-3">
              <strong>{{ '::CurrentPeriod' | abpLocalization }}:</strong>
              {{ d.currentInvoiceStart | date:'dd/MM' }} – {{ d.currentInvoiceEnd | date:'dd/MM/yyyy' }}
            </div>
            <div class="col-md-3">
              <strong>{{ '::Amount' | abpLocalization }}:</strong>
              <span class="fw-bold">{{ d.totalPerInterval | number:'1.2-2' }}</span>
            </div>
          </div>

          <div class="row g-2 mt-2 small text-muted">
            @if (d.trialEndDate) {
              <div class="col-md-3"><strong>{{ '::TrialEndDate' | abpLocalization }}:</strong> {{ d.trialEndDate | date:'dd/MM/yyyy' }}</div>
            }
            @if ((d.daysUntilDue ?? 0) > 0) {
              <div class="col-md-3"><strong>{{ '::DaysUntilDue' | abpLocalization }}:</strong> {{ d.daysUntilDue }}</div>
            }
            @if ((d.cancelAfterGraceDays ?? 0) > 0) {
              <div class="col-md-3"><strong>{{ '::CancelAfterGraceDays' | abpLocalization }}:</strong> {{ d.cancelAfterGraceDays }}</div>
            }
            @if (d.followCalendarMonths) {
              <div class="col-md-3"><span class="badge bg-info text-dark">{{ '::FollowCalendarMonths' | abpLocalization }}</span></div>
            }
            @if (d.cancelAtPeriodEnd) {
              <div class="col-md-3"><span class="badge bg-warning text-dark">{{ '::CancelAtPeriodEnd' | abpLocalization }}</span></div>
            }
            @if (d.cancellationDate) {
              <div class="col-md-3"><strong>{{ '::CancellationDate' | abpLocalization }}:</strong> {{ d.cancellationDate | date:'dd/MM/yyyy' }}</div>
            }
          </div>

          <div class="mt-3 d-flex flex-wrap gap-2">
            @if (d.status !== 3 && d.status !== 4) {
              <a class="btn btn-sm btn-outline-primary" [routerLink]="['/sales/subscriptions', d.id, 'edit']">
                <i class="fa fa-edit me-1"></i>{{ '::Edit' | abpLocalization }}
              </a>
            }
            @if (d.status === 0) {
              <button class="btn btn-sm btn-success" (click)="generateInvoice()">
                <i class="fa fa-file-invoice me-1"></i>{{ '::GenerateInvoice' | abpLocalization }}
              </button>
              <button class="btn btn-sm btn-outline-success" (click)="generateCatchUpInvoices()">
                <i class="fa fa-layer-group me-1"></i>{{ '::GenerateCatchUpInvoices' | abpLocalization }}
              </button>
              <button class="btn btn-sm btn-primary" (click)="advancePeriod()">
                <i class="fa fa-forward me-1"></i>Advance Period
              </button>
              <button class="btn btn-sm btn-outline-warning" (click)="pause()">
                <i class="fa fa-pause me-1"></i>{{ '::Pause' | abpLocalization }}
              </button>
            }
            @if (d.status === 1 || d.status === 2 || d.status === 5) {
              <button class="btn btn-sm btn-success" (click)="reactivate()">
                <i class="fa fa-play me-1"></i>{{ '::Reactivate' | abpLocalization }}
              </button>
            }
            @if (d.status !== 3 && d.status !== 4) {
              <button class="btn btn-sm btn-outline-secondary" (click)="syncStatus()">
                <i class="fa fa-sync me-1"></i>{{ '::SyncStatus' | abpLocalization }}
              </button>
              <button class="btn btn-sm btn-danger" (click)="cancel()">
                <i class="fa fa-times me-1"></i>{{ '::Cancel' | abpLocalization }}
              </button>
            }
            @if (d.status === 3) {
              <button class="btn btn-sm btn-success" (click)="restart()">
                <i class="fa fa-rotate-right me-1"></i>{{ '::Restart' | abpLocalization }}
              </button>
            }
          </div>
        </div></div>

        @if ((d.plans ?? []).length > 0) {
          <div class="card mb-3"><div class="card-body">
            <h6>{{ '::Plans' | abpLocalization }}</h6>
            <table class="table table-sm mb-0">
              <thead><tr>
                <th>{{ '::Item' | abpLocalization }}</th>
                <th class="text-end">{{ '::Quantity' | abpLocalization }}</th>
                <th class="text-end">{{ '::Rate' | abpLocalization }}</th>
                <th class="text-end">{{ '::Amount' | abpLocalization }}</th>
              </tr></thead>
              <tbody>
                @for (p of d.plans; track p.id) {
                  <tr>
                    <td>{{ p.itemName ?? '—' }}</td>
                    <td class="text-end">{{ p.qty }}</td>
                    <td class="text-end">{{ p.rate | number:'1.2-2' }}</td>
                    <td class="text-end fw-bold">{{ ((p.qty ?? 0) * (p.rate ?? 0)) | number:'1.2-2' }}</td>
                  </tr>
                }
              </tbody>
            </table>
          </div></div>
        }

        <div class="card mb-3"><div class="card-body">
          <h6>{{ '::GeneratedInvoices' | abpLocalization }}</h6>
          @if (invoices.length === 0) {
            <p class="text-muted small mb-0">{{ '::NoInvoicesYet' | abpLocalization }}</p>
          } @else {
            <table class="table table-sm table-hover mb-0">
              <thead><tr>
                <th>{{ '::InvoiceNumber' | abpLocalization }}</th>
                <th>{{ '::InvoiceType' | abpLocalization }}</th>
                <th>{{ '::IssueDate' | abpLocalization }}</th>
                <th>{{ '::DueDate' | abpLocalization }}</th>
                <th>{{ '::BillingPeriod' | abpLocalization }}</th>
                <th class="text-end">{{ '::GrandTotal' | abpLocalization }}</th>
                <th class="text-end">{{ '::OutstandingAmount' | abpLocalization }}</th>
                <th>{{ '::Status' | abpLocalization }}</th>
              </tr></thead>
              <tbody>
                @for (inv of invoices; track inv.id) {
                  <tr>
                    <td>
                      <a [routerLink]="getInvoiceRoute(inv)" class="fw-semibold text-decoration-none">
                        {{ inv.invoiceNumber }}
                      </a>
                    </td>
                    <td><span class="badge bg-light text-dark border">{{ inv.invoiceType }}</span></td>
                    <td>{{ inv.issueDate | date:'dd/MM/yyyy' }}</td>
                    <td>{{ inv.dueDate ? (inv.dueDate | date:'dd/MM/yyyy') : '—' }}</td>
                    <td class="small text-muted">
                      @if (inv.fromDate && inv.toDate) {
                        {{ inv.fromDate | date:'dd/MM/yyyy' }} – {{ inv.toDate | date:'dd/MM/yyyy' }}
                      } @else {
                        —
                      }
                    </td>
                    <td class="text-end fw-bold">{{ inv.grandTotal | number:'1.2-2' }}</td>
                    <td class="text-end">{{ inv.outstandingAmount | number:'1.2-2' }}</td>
                    <td><span class="badge" [ngClass]="invoiceStatusClass(inv.status)">{{ invoiceStatusLabel(inv.status) }}</span></td>
                  </tr>
                }
              </tbody>
            </table>
          }
        </div></div>

        <app-document-connections documentType="Subscription" [documentId]="d.id!" />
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
  invoices: SubscriptionInvoiceListItemDto[] = [];
  l = (key: string) => this.localization.instant(key);

  ngOnInit() { this.load(); }

  load() {
    const id = this.route.snapshot.paramMap.get('id')!;
    this.service.get(id).subscribe({
      next: (r) => {
        this.d = r;
        this.loadInvoices(id);
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')),
    });
  }

  private loadInvoices(id: string) {
    if (!this.service.getInvoices) return;
    this.service.getInvoices(id).subscribe({
      next: (list) => { this.invoices = list ?? []; },
      error: () => { this.invoices = []; },
    });
  }

  advancePeriod() {
    const id = this.route.snapshot.paramMap.get('id')!;
    this.service.advancePeriod(id).subscribe({ next: () => this.load(), error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')) });
  }

  pause() {
    const id = this.route.snapshot.paramMap.get('id')!;
    this.confirmation.warn('::ConfirmPauseSubscription', '::AreYouSure').subscribe((status) => {
      if (status !== Confirmation.Status.confirm) return;
      this.service.pause(id).subscribe({
        next: () => {
          this.load();
          this.toaster.success(this.l('::SuccessfullyPaused'));
        },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, this.l('::OperationFailed'))),
      });
    });
  }

  reactivate() {
    const id = this.route.snapshot.paramMap.get('id')!;
    this.service.reactivate(id).subscribe({
      next: () => {
        this.load();
        this.toaster.success(this.l('::SuccessfullyReactivated'));
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, this.l('::OperationFailed'))),
    });
  }

  restart() {
    const id = this.route.snapshot.paramMap.get('id')!;
    this.confirmation.warn('::ConfirmRestartSubscription', '::AreYouSure').subscribe((status) => {
      if (status !== Confirmation.Status.confirm) return;
      this.service.restart(id).subscribe({
        next: () => {
          this.load();
          this.toaster.success(this.l('::SuccessfullyRestarted'));
        },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, this.l('::OperationFailed'))),
      });
    });
  }

  syncStatus() {
    const id = this.route.snapshot.paramMap.get('id')!;
    this.service.syncStatus(id).subscribe({
      next: () => {
        this.load();
        this.toaster.success(this.l('::StatusSynced'));
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, this.l('::OperationFailed'))),
    });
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

  getInvoiceRoute(inv: SubscriptionInvoiceListItemDto): string[] {
    return inv.invoiceType === 'PurchaseInvoice'
      ? ['/purchasing/invoices', inv.id!]
      : ['/sales/invoices', inv.id!];
  }

  statusLabel(s: number | undefined) {
    return ['Active', 'Past Due', 'Unpaid', 'Cancelled', 'Completed', 'Grace Period'][s ?? 0] ?? 'Active';
  }

  statusClass(s: number | undefined) {
    return ['bg-success', 'bg-warning text-dark', 'bg-danger', 'bg-secondary', 'bg-info', 'bg-warning text-dark'][s ?? 0] ?? 'bg-success';
  }

  invoiceStatusLabel(s: number | undefined) {
    return ['Draft', 'Submitted', 'Approved', 'Posted', 'Cancelled'][s ?? 0] ?? 'Draft';
  }

  invoiceStatusClass(s: number | undefined) {
    return ['bg-secondary', 'bg-info', 'bg-primary', 'bg-success', 'bg-danger'][s ?? 0] ?? 'bg-secondary';
  }
}
