import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { StatusBadgeComponent } from '../../shared/components/status-badge/status-badge.component';
import { BreadcrumbComponent } from '../../shared/components/breadcrumb/breadcrumb.component';
import { ActivityLogComponent } from '../../shared/components/activity-log/activity-log.component';
import { DocumentConnectionsComponent } from '../../shared/components/document-connections/document-connections.component';
import { DocumentWorkflowComponent, WorkflowAction } from '../../shared/components/document-workflow/document-workflow.component';
import { TimesheetService } from '../../proxy/projects/timesheet.service';
import { CompanyService } from '../../proxy/core/company.service';
import type { TimesheetDto } from '../../proxy/projects/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';
import { timesheetStatusName } from './timesheet-time.util';

@Component({
  selector: 'app-timesheet-detail',
  standalone: true,
  imports: [CommonModule, RouterModule, PageModule, LocalizationPipe, StatusBadgeComponent, BreadcrumbComponent, DocumentWorkflowComponent, ActivityLogComponent, DocumentConnectionsComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <app-breadcrumb />
    <abp-page [title]="ts()?.title || ts()?.employeeName || ('::Timesheet' | abpLocalization)">
      @if (!ts()) {
        <div class="text-center py-5"><i class="fa fa-spinner fa-spin fa-2x"></i></div>
      } @else {
        <app-document-workflow [actions]="workflowActions" (actionClicked)="onAction($event)" />

        <div class="row mb-4">
          <div class="col-md-4">
            <div class="card">
              <div class="card-body text-center">
                <div class="text-muted small">{{ '::TotalHours' | abpLocalization }}</div>
                <div class="fs-2 fw-bold text-primary">{{ ts()!.totalHours | number:'1.1-1' }}h</div>
              </div>
            </div>
          </div>
          <div class="col-md-4">
            <div class="card">
              <div class="card-body text-center">
                <div class="text-muted small">{{ '::BillableHours' | abpLocalization }}</div>
                <div class="fs-2 fw-bold text-success">{{ ts()!.totalBillableHours | number:'1.1-1' }}h</div>
              </div>
            </div>
          </div>
          <div class="col-md-4">
            <div class="card">
              <div class="card-body text-center">
                <div class="text-muted small">{{ '::TotalBillingAmount' | abpLocalization }}</div>
                <div class="fs-2 fw-bold">{{ currency }} {{ ts()!.totalBillingAmount | number:'1.2-2' }}</div>
                @if (isForeign) {
                  <div class="small text-muted">{{ companyCurrency() }} {{ (ts()!.totalBillingAmount ?? 0) * (ts()!.exchangeRate ?? 0) | number:'1.2-2' }}</div>
                }
              </div>
            </div>
          </div>
        </div>

        <!-- Info -->
        <div class="card mb-4">
          <div class="card-body">
            <div class="row">
              <div class="col-md-6">
                <table class="table table-borderless table-sm mb-0">
                  @if (ts()!.title) {
                    <tr><td class="text-muted">{{ '::Title' | abpLocalization }}</td><td class="fw-medium">{{ ts()!.title }}</td></tr>
                  }
                  <tr><td class="text-muted">{{ '::Status' | abpLocalization }}</td><td><app-status-badge [status]="getStatusLabel(ts()!.status)" /></td></tr>
                  <tr><td class="text-muted">{{ '::Employee' | abpLocalization }}</td><td>
                    @if (ts()!.employeeId) {
                      <a [routerLink]="['/hr/employees', ts()!.employeeId]">{{ ts()!.employeeName || ts()!.employeeId }}</a>
                    } @else { {{ ts()!.employeeName || '—' }} }
                  </td></tr>
                  @if (ts()!.customerId) {
                    <tr><td class="text-muted">{{ '::Customer' | abpLocalization }}</td><td><a [routerLink]="['/customers', ts()!.customerId]">{{ ts()!.customerName || '—' }}</a></td></tr>
                  }
                </table>
              </div>
              <div class="col-md-6">
                <table class="table table-borderless table-sm mb-0">
                  <tr><td class="text-muted">{{ '::StartDate' | abpLocalization }}</td><td>{{ ts()!.startDate | date:'dd/MM/yyyy' }}</td></tr>
                  <tr><td class="text-muted">{{ '::EndDate' | abpLocalization }}</td><td>{{ ts()!.endDate | date:'dd/MM/yyyy' }}</td></tr>
                  @if ((ts()!.totalBillableHours ?? 0) > 0) {
                    <tr>
                      <td class="text-muted">{{ '::PerBilled' | abpLocalization }}</td>
                      <td>{{ ts()!.perBilled | number:'1.0-2' }}% ({{ currency }} {{ ts()!.totalBilledAmount | number:'1.2-2' }})</td>
                    </tr>
                  }
                  @if (isForeign) {
                    <tr><td class="text-muted">{{ '::ExchangeRate' | abpLocalization }}</td><td>{{ ts()!.exchangeRate | number:'1.0-9' }}</td></tr>
                  }
                </table>
              </div>
            </div>
            @if (ts()!.note) { <p class="mb-0 mt-3 text-muted" style="white-space: pre-line">{{ ts()!.note }}</p> }
          </div>
        </div>

        <!-- Time Entries -->
        <div class="card">
          <div class="card-header"><h6 class="card-title mb-0"><i class="fa fa-clock me-2"></i>{{ '::TimeLogs' | abpLocalization }}</h6></div>
          <div class="card-body p-0 table-responsive">
            <table class="table table-hover align-middle mb-0">
              <thead class="table-light">
                <tr>
                  <th>#</th>
                  <th>{{ '::ActivityType' | abpLocalization }}</th>
                  <th>{{ '::Project' | abpLocalization }}</th>
                  <th>{{ '::FromTime' | abpLocalization }}</th>
                  <th>{{ '::ToTime' | abpLocalization }}</th>
                  <th class="text-end">{{ '::Hours' | abpLocalization }}</th>
                  <th class="text-end">{{ '::BillingHours' | abpLocalization }}</th>
                  <th class="text-end">{{ '::BillingRate' | abpLocalization }} ({{ currency }})</th>
                  <th class="text-end">{{ '::Amount' | abpLocalization }} ({{ currency }})</th>
                  <th>{{ '::SalesInvoice' | abpLocalization }}</th>
                </tr>
              </thead>
              <tbody>
                @for (detail of ts()!.details; track $index; let i = $index) {
                  <tr>
                    <td>{{ i + 1 }}</td>
                    <td>
                      {{ detail.activityType || '—' }}
                      @if (detail.description) { <div class="small text-muted">{{ detail.description }}</div> }
                    </td>
                    <td>
                      @if (detail.projectId) { <a [routerLink]="['/projects', detail.projectId]">{{ detail.projectName || '—' }}</a> } @else { — }
                      @if (detail.taskSubject) {
                        <div class="small text-muted">{{ detail.taskSubject }}
                          @if (detail.isCompleted) { <i class="fa fa-check text-success" [title]="'::Completed' | abpLocalization"></i> }
                        </div>
                      }
                    </td>
                    <td class="text-nowrap">{{ detail.fromTime | date:'dd/MM/yyyy HH:mm' }}</td>
                    <td class="text-nowrap">{{ detail.toTime | date:'dd/MM/yyyy HH:mm' }}</td>
                    <td class="text-end">{{ detail.hours | number:'1.0-2' }}</td>
                    @if (detail.isBillable) {
                      <td class="text-end">{{ detail.billingHours | number:'1.0-2' }}</td>
                      <td class="text-end">{{ detail.billingRate | number:'1.2-2' }}</td>
                      <td class="text-end">{{ detail.billingAmount | number:'1.2-2' }}</td>
                    } @else {
                      <td colspan="3" class="text-center text-muted">{{ '::NotBillable' | abpLocalization }}</td>
                    }
                    <td>
                      @if (detail.salesInvoiceId) {
                        <a [routerLink]="['/sales/invoices', detail.salesInvoiceId]">{{ detail.salesInvoiceNumber || ('::View' | abpLocalization) }}</a>
                      } @else { — }
                    </td>
                  </tr>
                }
              </tbody>
            </table>
          </div>
        </div>

        <div class="mt-3">
          <app-document-connections documentType="Timesheet" [documentId]="ts()!.id!" />
          <app-activity-log documentType="Timesheet" [documentId]="ts()!.id!" />
        </div>
      }
    </abp-page>
  `
})
export class TimesheetDetailComponent implements OnInit {
  private route = inject(ActivatedRoute);
  private router = inject(Router);
  private timesheetService = inject(TimesheetService);
  private companyService = inject(CompanyService, { optional: true });
  private confirmation = inject(ConfirmationService);
  private toaster = inject(ToasterService);

  ts = signal<TimesheetDto | null>(null);
  companyCurrency = signal<string>('MYR');

  readonly getStatusLabel = timesheetStatusName;

  /** Currency of the rates on this timesheet. */
  get currency(): string { return this.ts()?.currency || this.companyCurrency(); }
  get isForeign(): boolean { return this.currency !== this.companyCurrency(); }

  get workflowActions(): WorkflowAction[] {
    const t = this.ts();
    if (!t) return [];
    const actions: WorkflowAction[] = [];
    if (t.status === 0) {
      actions.push({ name: 'submit', label: '::Submit', icon: 'paper-plane', color: 'primary' });
    }
    // Submitted and Partially Billed timesheets still have time to charge
    if ((t.status === 1 || t.status === 4) && (t.totalBillableHours ?? 0) > (t.totalBilledHours ?? 0)) {
      actions.push({ name: 'bill', label: '::CreateSalesInvoice', icon: 'file-invoice', color: 'primary' });
    }
    if (t.status === 0 || t.status === 1 || t.status === 4) {
      actions.push({ name: 'edit', label: '::Edit', icon: 'edit', color: 'secondary' });
    }
    if (t.status === 1) {
      actions.push({ name: 'cancel', label: '::Cancel', icon: 'ban', color: 'danger' });
    }
    return actions;
  }

  ngOnInit(): void {
    const id = this.route.snapshot.paramMap.get('id')!;
    this.timesheetService.get(id).subscribe({
      next: data => {
        this.ts.set(data);
        if (data.companyId) {
          this.companyService?.get(data.companyId).subscribe({
            next: c => { if (c.currencyCode) this.companyCurrency.set(c.currencyCode); },
            error: (err: any) => this.showError(err),
          });
        }
      },
      error: (err: any) => this.showError(err),
    });
  }

  private showError(err: any): void {
    this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
  }

  onAction(action: string): void {
    const id = this.ts()!.id;
    switch (action) {
      case 'edit':
        this.router.navigate(['/projects/timesheets', id, 'edit']);
        break;
      case 'bill':
        this.router.navigate(['/projects/timesheet-billing'], { queryParams: { timesheetId: id } });
        break;
      case 'submit':
        this.timesheetService.submit(id).subscribe({ next: () => this.reload(), error: (err: any) => this.showError(err) });
        break;
      case 'cancel':
        this.confirmation.warn('::CancelConfirmation', '::AreYouSure').subscribe(s => {
          if (s === Confirmation.Status.confirm) {
            this.timesheetService.cancel(id).subscribe({ next: () => this.reload(), error: (err: any) => this.showError(err) });
          }
        });
        break;
    }
  }

  private reload(): void {
    const id = this.route.snapshot.paramMap.get('id')!;
    this.timesheetService.get(id).subscribe({
      next: (data) => this.ts.set(data),
      error: (err: any) => this.showError(err)
    });
  }
}
