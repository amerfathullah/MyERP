import { Component, inject, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { LoadingOverlayComponent } from '../../shared/components/loading-overlay/loading-overlay.component';
import { StatusBadgeComponent } from '../../shared/components/status-badge/status-badge.component';
import { BreadcrumbComponent } from '../../shared/components/breadcrumb/breadcrumb.component';
import { ActivityLogComponent } from '../../shared/components/activity-log/activity-log.component';
import { DocumentConnectionsComponent } from '../../shared/components/document-connections/document-connections.component';
import { InstallationNoteService } from '../../proxy/sales/installation-note.service';
import type { InstallationNoteDto } from '../../proxy/sales/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-installation-note-detail',
  standalone: true,
  imports: [CommonModule, RouterModule, PageModule, LocalizationPipe, LoadingOverlayComponent, StatusBadgeComponent, BreadcrumbComponent, ActivityLogComponent, DocumentConnectionsComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <app-breadcrumb />
    @if (isLoading) { <app-loading-overlay /> }
    @if (!isLoading && note) {
      <abp-page [title]="note.installationNumber ?? 'Installation Note'">
        <div class="d-flex justify-content-between align-items-center mb-4">
          <app-status-badge [status]="note.status ?? 'Draft'" />
          <div class="btn-group btn-group-sm">
            @if (note.status === 'Draft') {
              <button class="btn btn-outline-success" (click)="submit()"><i class="fa fa-check me-1"></i>{{ '::Submit' | abpLocalization }}</button>
              <button class="btn btn-outline-danger" (click)="cancel()"><i class="fa fa-times me-1"></i>{{ '::Cancel' | abpLocalization }}</button>
            }
            @if (note.status === 'Submitted') {
              <button class="btn btn-outline-danger" (click)="cancel()"><i class="fa fa-times me-1"></i>{{ '::Cancel' | abpLocalization }}</button>
            }
          </div>
        </div>

        <div class="card mb-3"><div class="card-body">
          <div class="row">
            <div class="col-md-4">
              <strong>{{ '::Customer' | abpLocalization }}:</strong>
              @if (note.customerId) {
                <a class="ms-1" [routerLink]="['/customers', note.customerId]">{{ note.customerName || note.customerId }}</a>
              } @else { — }
            </div>
            <div class="col-md-4"><strong>{{ '::InstallationDate' | abpLocalization }}:</strong> {{ note.installationDate | date:'dd/MM/yyyy' }}</div>
            <div class="col-md-4">
              <strong>{{ '::DeliveryNote' | abpLocalization }}:</strong>
              @if (note.deliveryNoteId) {
                <a class="ms-1" [routerLink]="['/sales/delivery-notes', note.deliveryNoteId]">{{ note.deliveryNoteNumber || note.deliveryNoteId }}</a>
              } @else { — }
            </div>
          </div>
        </div></div>

        @if (note.items && note.items.length > 0) {
          <div class="card mb-3"><div class="card-body">
            <h6 class="card-title">{{ '::InstalledItems' | abpLocalization }}</h6>
            <table class="table table-sm mb-0">
              <thead><tr>
                <th>{{ '::Item' | abpLocalization }}</th>
                <th class="text-end">{{ '::Quantity' | abpLocalization }}</th>
                <th>{{ '::SerialNo' | abpLocalization }}</th>
              </tr></thead>
              <tbody>
                @for (item of note.items; let i = $index; track i) {
                  <tr>
                    <td>{{ item.itemName || item.itemId || '—' }}</td>
                    <td class="text-end">{{ item.qty }}</td>
                    <td>{{ item.serialNo ?? '—' }}</td>
                  </tr>
                }
              </tbody>
            </table>
          </div></div>
        }

        <app-document-connections documentType="InstallationNote" [documentId]="note.id!" />
        <app-activity-log documentType="InstallationNote" [documentId]="note.id!" />
      </abp-page>
    }
  `
})
export class InstallationNoteDetailComponent implements OnInit {
  private route = inject(ActivatedRoute);
  private router = inject(Router);
  private service = inject(InstallationNoteService);
  private toaster = inject(ToasterService);
  private confirmation = inject(ConfirmationService);

  note: InstallationNoteDto | null = null;
  isLoading = false;

  ngOnInit() {
    const id = this.route.snapshot.paramMap.get('id');
    if (id) this.load(id);
  }

  load(id: string) {
    this.isLoading = true;
    this.service.get(id).subscribe({
      next: n => { this.note = n; this.isLoading = false; },
      error: (err: any) => {
        this.isLoading = false;
        this.handleError(err);
      }
    });
  }

  submit() {
    if (!this.note?.id) return;
    const id = this.note.id;
    this.service.submit(id).subscribe({
      next: () => { this.toaster.success('::SuccessfullySubmitted'); this.load(id); },
      error: (err: any) => this.handleError(err),
    });
  }

  cancel() {
    if (!this.note?.id) return;
    const id = this.note.id;
    this.confirmation.warn('::CancelConfirmation', '::AreYouSure').subscribe(status => {
      if (status !== Confirmation.Status.confirm) return;
      this.service.cancel(id).subscribe({
        next: () => { this.toaster.success('::SuccessfullyCancelled'); this.load(id); },
        error: (err: any) => this.handleError(err),
      });
    });
  }

  private handleError(err: any): void {
    this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
  }
}
