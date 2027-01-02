import { Component, inject, OnDestroy, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, RouterModule } from '@angular/router';
import { Subscription } from 'rxjs';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { IssueDetailService } from '../../shared/services/detail-services';
import { CustomerService } from '../../proxy/sales/customer.service';
import { EmployeeService } from '../../proxy/human-resources/employee.service';
import type { IssueDto } from '../../proxy/support/models';

import { BreadcrumbComponent } from '../../shared/components/breadcrumb/breadcrumb.component';
import { ActivityLogComponent } from '../../shared/components/activity-log/activity-log.component';
import { DocumentConnectionsComponent } from '../../shared/components/document-connections/document-connections.component';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';
import { ShortIdPipe } from '../../shared/pipes/short-id.pipe';

@Component({
  selector: 'app-issue-detail', standalone: true,
  imports: [ShortIdPipe, BreadcrumbComponent, ActivityLogComponent, DocumentConnectionsComponent, CommonModule, FormsModule, RouterModule, PageModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::Issues' | abpLocalization">
      <app-breadcrumb />
      @if (d) {
        <div class="card mb-3"><div class="card-body">
          <div class="d-flex justify-content-between align-items-start gap-2">
            <div>
              <h5 class="mb-1">{{ d.subject }}</h5>
              @if (d.splitFromIssueId) {
                <small class="text-muted">
                  {{ '::SplitFrom' | abpLocalization }}:
                  <a [routerLink]="['/support/issues', d.splitFromIssueId]">{{ d.splitFromIssueId | shortId }}</a>
                </small>
              }
            </div>
            <div class="d-flex gap-2">
              @if ((d.status ?? 0) < 3) {
                <a [routerLink]="['/support/issues', d.id, 'edit']" class="btn btn-sm btn-outline-primary">
                  <i class="fa fa-pen me-1"></i>{{ '::Edit' | abpLocalization }}
                </a>
              }
              <a routerLink="/support/issues" class="btn btn-sm btn-outline-secondary">
                <i class="fa fa-arrow-left me-1"></i>{{ '::Back' | abpLocalization }}
              </a>
            </div>
          </div>

          <div class="row mt-3 g-2">
            <div class="col-md-3"><strong>{{ '::Priority' | abpLocalization }}:</strong> {{ d.priority }}</div>
            <div class="col-md-3"><strong>{{ '::Status' | abpLocalization }}:</strong> <span class="badge bg-info">{{ ['Open','Replied','On Hold','Closed','Cancelled'][d.status ?? 0] }}</span></div>
            <div class="col-md-3"><strong>{{ '::Type' | abpLocalization }}:</strong> {{ d.issueType ?? '—' }}</div>
            <div class="col-md-3"><strong>{{ '::Date' | abpLocalization }}:</strong> {{ d.openingDate | date:'dd/MM/yyyy' }}</div>
          </div>
          <div class="row mt-2 g-2">
            <div class="col-md-3"><strong>{{ '::Customer' | abpLocalization }}:</strong> {{ customerName() || '—' }}</div>
            <div class="col-md-3"><strong>{{ '::AssignedTo' | abpLocalization }}:</strong> {{ assigneeName() || '—' }}</div>
            <div class="col-md-3"><strong>{{ '::RaisedVia' | abpLocalization }}:</strong> {{ d.raisedVia ?? '—' }}</div>
            <div class="col-md-3"><strong>{{ '::HoldTime' | abpLocalization }}:</strong> {{ formatHoldHours(d.totalHoldTimeSeconds) }}</div>
          </div>

          @if (d.serviceLevelAgreementId) {
            <div class="row mt-2 g-2">
              <div class="col-md-3"><strong>{{ '::AgreementStatus' | abpLocalization }}:</strong> <span [class]="agreementStatusClass(d.agreementStatus)">{{ agreementStatusLabel(d.agreementStatus) }}</span></div>
              <div class="col-md-3"><strong>{{ '::FirstResponseTime' | abpLocalization }}:</strong> {{ d.firstResponseTime ?? '—' }}h</div>
              <div class="col-md-3"><strong>{{ '::ResolutionTime' | abpLocalization }}:</strong> {{ d.resolutionTime ?? '—' }}h</div>
              <div class="col-md-3"><strong>{{ '::ActualFirstResponse' | abpLocalization }}:</strong> {{ d.firstRespondedOn ? ((d.actualFirstResponseTimeHours ?? 0) | number:'1.1-2') + 'h' : '—' }}</div>
            </div>
            <div class="row mt-2 g-2">
              <div class="col-md-3"><strong>{{ '::RespondBy' | abpLocalization }}:</strong> {{ d.responseByDate ? (d.responseByDate | date:'dd/MM/yyyy HH:mm') : '—' }}</div>
              <div class="col-md-3"><strong>{{ '::ResolveBy' | abpLocalization }}:</strong> {{ d.resolutionByDate ? (d.resolutionByDate | date:'dd/MM/yyyy HH:mm') : '—' }}</div>
              <div class="col-md-3"><strong>{{ '::ActualResolution' | abpLocalization }}:</strong> {{ d.resolutionDate ? ((d.actualResolutionTimeHours ?? 0) | number:'1.1-2') + 'h' : '—' }}</div>
            </div>
          }

          @if (d.description) { <div class="mt-3"><strong>{{ '::Description' | abpLocalization }}:</strong><p class="mt-1 mb-0">{{ d.description }}</p></div> }
          @if (d.resolution) { <div class="mt-3 p-2 bg-light rounded border"><strong>{{ '::Resolution' | abpLocalization }}:</strong><p class="mt-1 mb-0">{{ d.resolution }}</p></div> }

          <div class="mt-3 d-flex flex-wrap gap-2">
            @if (d.status === 0) { <button type="button" class="btn btn-sm btn-success" [disabled]="busy" (click)="action('reply')"><i class="fa fa-reply me-1"></i>Reply</button> }
            @if ((d.status ?? 0) < 3) { <button type="button" class="btn btn-sm btn-primary" [disabled]="busy" (click)="showResolvePrompt = !showResolvePrompt"><i class="fa fa-check me-1"></i>Resolve</button> }
            @if (d.status === 0 || d.status === 1) { <button type="button" class="btn btn-sm btn-outline-warning" [disabled]="busy" (click)="action('hold')"><i class="fa fa-pause me-1"></i>{{ '::Hold' | abpLocalization }}</button> }
            @if (d.status === 1 || d.status === 2 || d.status === 3) { <button type="button" class="btn btn-sm btn-outline-primary" [disabled]="busy" (click)="action('reopen')"><i class="fa fa-rotate-left me-1"></i>{{ '::Reopen' | abpLocalization }}</button> }
            @if ((d.status ?? 0) < 4) { <button type="button" class="btn btn-sm btn-outline-danger" [disabled]="busy" (click)="confirmCancel()"><i class="fa fa-ban me-1"></i>{{ '::Cancel' | abpLocalization }}</button> }
            <button type="button" class="btn btn-sm btn-outline-secondary" [disabled]="busy" (click)="showSplitPrompt = !showSplitPrompt"><i class="fa fa-code-branch me-1"></i>{{ '::Split' | abpLocalization }}</button>
            @if (d.serviceLevelAgreementId && (d.status ?? 0) < 3) {
              <button type="button" class="btn btn-sm btn-outline-warning" [disabled]="busy" (click)="showResetSlaPrompt = !showResetSlaPrompt"><i class="fa fa-rotate me-1"></i>{{ '::ResetSla' | abpLocalization }}</button>
            }
          </div>

          @if (showResolvePrompt) {
            <div class="mt-3 p-3 border rounded">
              <label class="form-label">{{ '::ResolutionNotes' | abpLocalization }}</label>
              <textarea class="form-control mb-2" rows="2" [(ngModel)]="resolutionText" [placeholder]="'::ResolutionNotes' | abpLocalization"></textarea>
              <button type="button" class="btn btn-sm btn-primary me-2" [disabled]="busy" (click)="action('resolve')">{{ '::Confirm' | abpLocalization }}</button>
              <button type="button" class="btn btn-sm btn-outline-secondary" (click)="showResolvePrompt = false">{{ '::Cancel' | abpLocalization }}</button>
            </div>
          }
          @if (showSplitPrompt) {
            <div class="mt-3 p-3 border rounded">
              <label class="form-label">{{ '::Subject' | abpLocalization }}</label>
              <input class="form-control mb-2" [(ngModel)]="splitSubject" [placeholder]="'::Subject' | abpLocalization" />
              <button type="button" class="btn btn-sm btn-primary me-2" [disabled]="busy || !splitSubject.trim()" (click)="action('split')">{{ '::Confirm' | abpLocalization }}</button>
              <button type="button" class="btn btn-sm btn-outline-secondary" (click)="showSplitPrompt = false">{{ '::Cancel' | abpLocalization }}</button>
            </div>
          }
          @if (showResetSlaPrompt) {
            <div class="mt-3 p-3 border rounded">
              <label class="form-label">{{ '::ResetReason' | abpLocalization }}</label>
              <input class="form-control mb-2" [(ngModel)]="resetSlaReason" [placeholder]="'::ResetReason' | abpLocalization" />
              <label class="form-label">{{ '::NewPriorityOptional' | abpLocalization }}</label>
              <input class="form-control mb-2" [(ngModel)]="resetSlaNewPriority" [placeholder]="'::Priority' | abpLocalization" />
              <button type="button" class="btn btn-sm btn-warning me-2" [disabled]="busy || !resetSlaReason.trim()" (click)="action('resetSla')">{{ '::Confirm' | abpLocalization }}</button>
              <button type="button" class="btn btn-sm btn-outline-secondary" (click)="showResetSlaPrompt = false">{{ '::Cancel' | abpLocalization }}</button>
            </div>
          }
        </div></div>

        @if (d.id) {
          <app-document-connections documentType="Issue" [documentId]="d.id" />
          <app-activity-log documentType="Issue" [documentId]="d.id" />
        }
      }
    </abp-page>
  `,
})
export class IssueDetailComponent implements OnInit, OnDestroy {
  private route = inject(ActivatedRoute);
  private service = inject(IssueDetailService);
  private toaster = inject(ToasterService);
  private confirmation = inject(ConfirmationService, { optional: true });
  private customerService = inject(CustomerService, { optional: true });
  private employeeService = inject(EmployeeService, { optional: true });
  private routeSub?: Subscription;
  private currentId: string | null = null;

  d: IssueDto | null = null;
  customerName = signal('');
  assigneeName = signal('');
  busy = false;
  showResolvePrompt = false;
  resolutionText = '';
  showSplitPrompt = false;
  splitSubject = '';
  showResetSlaPrompt = false;
  resetSlaReason = '';
  resetSlaNewPriority = '';

  ngOnInit() {
    if (this.route.paramMap) {
      this.routeSub = this.route.paramMap.subscribe(params => {
        const id = params.get('id');
        if (id) this.loadIssue(id);
      });
    } else {
      const id = this.route.snapshot?.paramMap?.get('id');
      if (id) this.loadIssue(id);
    }
  }

  ngOnDestroy() {
    this.routeSub?.unsubscribe();
  }

  private loadIssue(id: string) {
    this.currentId = id;
    this.customerName.set('');
    this.assigneeName.set('');
    this.service.get(id).subscribe({
      next: (r) => {
        this.d = r;
        this.resolveNames(r);
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  private resolveNames(issue: IssueDto) {
    if (issue.customerId && this.customerService) {
      this.customerService.get(issue.customerId).subscribe({
        next: (c: any) => this.customerName.set(c.name || c.id),
      });
    }
    if (issue.assignedToId && this.employeeService) {
      this.employeeService.get(issue.assignedToId).subscribe({
        next: (e: any) => this.assigneeName.set(e.fullName || [e.firstName, e.lastName].filter(Boolean).join(' ') || e.id),
      });
    }
  }

  confirmCancel() {
    if (this.confirmation) {
      this.confirmation.warn('::CancelIssueConfirmation', '::AreYouSure').subscribe((status) => {
        if (status === Confirmation.Status.confirm) this.action('cancel');
      });
    } else {
      this.action('cancel');
    }
  }

  action(type: string) {
    const id = this.d?.id ?? this.currentId ?? this.route.snapshot?.paramMap?.get('id');
    if (!id) return;
    this.busy = true;
    const onSuccess = () => {
      this.busy = false;
      this.showResolvePrompt = false;
      this.resolutionText = '';
      this.showSplitPrompt = false;
      this.splitSubject = '';
      this.showResetSlaPrompt = false;
      this.resetSlaReason = '';
      this.resetSlaNewPriority = '';
      this.toaster.success('::SuccessfullyUpdated');
      this.loadIssue(id);
    };
    const onError = (err: any) => {
      this.busy = false;
      this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
    };

    if (type === 'reply') this.service.reply(id).subscribe({ next: onSuccess, error: onError });
    else if (type === 'resolve') this.service.resolve(id, { resolution: this.resolutionText.trim() || undefined }).subscribe({ next: onSuccess, error: onError });
    else if (type === 'hold') this.service.hold(id).subscribe({ next: onSuccess, error: onError });
    else if (type === 'reopen') this.service.reopen(id).subscribe({ next: onSuccess, error: onError });
    else if (type === 'cancel') this.service.cancel(id).subscribe({ next: onSuccess, error: onError });
    else if (type === 'split') this.service.split(id, this.splitSubject.trim()).subscribe({ next: onSuccess, error: onError });
    else if (type === 'resetSla') this.service.resetSla(id, this.resetSlaReason.trim(), this.resetSlaNewPriority.trim() || null).subscribe({ next: onSuccess, error: onError });
  }

  formatHoldHours(seconds: number | null | undefined): string {
    if (!seconds || seconds <= 0) return '0h';
    return `${(seconds / 3600).toFixed(2)}h`;
  }

  agreementStatusLabel(status: number | undefined): string {
    return ['First Response Due', 'Resolution Due', 'Fulfilled', 'Failed', 'Paused'][status ?? 0] ?? '—';
  }

  agreementStatusClass(status: number | undefined): string {
    switch (status) {
      case 2: return 'badge bg-success';
      case 3: return 'badge bg-danger';
      case 4: return 'badge bg-secondary';
      default: return 'badge bg-warning text-dark';
    }
  }
}
