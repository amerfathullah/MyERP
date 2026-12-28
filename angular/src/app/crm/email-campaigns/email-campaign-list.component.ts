import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { CampaignService } from '../../proxy/crm/campaign.service';
import { EmailCampaignService } from '../../proxy/crm/email-campaign.service';
import type { CampaignDto, EmailCampaignDto } from '../../proxy/crm/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

const STATUS_LABELS = ['Scheduled', 'In Progress', 'Completed', 'Unsubscribed'];
const STATUS_BADGES = ['bg-secondary', 'bg-info', 'bg-success', 'bg-danger'];

@Component({
  selector: 'app-email-campaign-list',
  standalone: true,
  imports: [CommonModule, FormsModule, RouterModule, PageModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::EmailCampaigns' | abpLocalization">
      <div class="d-flex flex-wrap justify-content-between align-items-center gap-2 mb-3">
        <div class="d-flex flex-wrap gap-2">
          <select class="form-select form-select-sm" style="width:200px"
            [(ngModel)]="filterCampaignId" (ngModelChange)="load()">
            <option value="">{{ '::AllCampaigns' | abpLocalization }}</option>
            @for (c of campaigns(); track c.id) {
              <option [value]="c.id">{{ c.campaignName }}</option>
            }
          </select>
          <select class="form-select form-select-sm" style="width:180px"
            [(ngModel)]="filterStatus" (ngModelChange)="load()">
            <option [ngValue]="null">{{ '::AllStatuses' | abpLocalization }}</option>
            <option [ngValue]="0">Scheduled</option>
            <option [ngValue]="1">In Progress</option>
            <option [ngValue]="2">Completed</option>
            <option [ngValue]="3">Unsubscribed</option>
          </select>
        </div>
        <button class="btn btn-primary btn-sm" routerLink="/crm/email-campaigns/new">
          <i class="fa fa-plus me-1"></i>{{ '::New' | abpLocalization }}
        </button>
      </div>
      <div class="table-responsive">
        <table class="table table-hover align-middle">
          <thead>
            <tr>
              <th>{{ '::Campaign' | abpLocalization }}</th>
              <th>{{ '::Recipient' | abpLocalization }}</th>
              <th>{{ '::StartDate' | abpLocalization }}</th>
              <th>{{ '::EndDate' | abpLocalization }}</th>
              <th>{{ '::Status' | abpLocalization }}</th>
              <th></th>
            </tr>
          </thead>
          <tbody>
            @for (item of items(); track item.id) {
              <tr>
                <td>{{ item.campaignName || item.campaignId }}</td>
                <td class="text-truncate" style="max-width:260px">{{ item.recipientName || item.recipientId }}</td>
                <td>{{ item.startDate | date:'dd/MM/yyyy' }}</td>
                <td>{{ item.endDate | date:'dd/MM/yyyy' }}</td>
                <td><span class="badge" [ngClass]="statusBadgeClass(item.status)">{{ statusLabel(item.status) }}</span></td>
                <td>
                  <div class="btn-group btn-group-sm">
                    @if (item.status !== 3) {
                      <button class="btn btn-outline-secondary" (click)="refreshStatus(item)" [title]="'::RefreshStatus' | abpLocalization">
                        <i class="fa fa-sync"></i>
                      </button>
                    }
                    @if (item.status !== 3 && item.status !== 2) {
                      <button class="btn btn-outline-warning" (click)="unsubscribe(item)" [title]="'::Unsubscribe' | abpLocalization">
                        <i class="fa fa-ban me-1"></i>{{ '::Unsubscribe' | abpLocalization }}
                      </button>
                    }
                    <button class="btn btn-outline-danger" (click)="delete(item)" [title]="'::Delete' | abpLocalization">
                      <i class="fa fa-trash"></i>
                    </button>
                  </div>
                </td>
              </tr>
            } @empty {
              <tr><td colspan="6" class="text-center text-muted py-4">{{ '::NoRecordsFound' | abpLocalization }}</td></tr>
            }
          </tbody>
        </table>
      </div>
    </abp-page>
  `,
})
export class EmailCampaignListComponent implements OnInit {
  private service = inject(EmailCampaignService);
  private campaignService = inject(CampaignService, { optional: true });
  private confirmation = inject(ConfirmationService, { optional: true });
  private toaster = inject(ToasterService);

  items = signal<EmailCampaignDto[]>([]);
  campaigns = signal<CampaignDto[]>([]);
  filterCampaignId = '';
  filterStatus: number | null = null;

  ngOnInit(): void {
    this.campaignService?.getList({ skipCount: 0, maxResultCount: 200, sorting: 'campaignName' } as any).subscribe({
      next: (r) => this.campaigns.set(r.items ?? []),
      error: () => { /* optional filter lookup */ },
    });
    this.load();
  }

  load(): void {
    this.service.getList({
      campaignId: this.filterCampaignId || undefined,
      status: this.filterStatus ?? undefined,
      skipCount: 0,
      maxResultCount: 200,
      sorting: '',
    } as any).subscribe({
      next: (r) => this.items.set(r.items ?? []),
      error: (err: { error?: { error?: { message?: string } } }) =>
        this.toaster.error(extractAbpErrorMessage(err, '::LoadFailed')),
    });
  }

  statusLabel(status: number | undefined): string { return STATUS_LABELS[status ?? 0] ?? 'Scheduled'; }

  statusBadgeClass(status: number | undefined): string { return STATUS_BADGES[status ?? 0] ?? 'bg-secondary'; }

  refreshStatus(item: EmailCampaignDto): void {
    this.service.refreshStatus(item.id!).subscribe({
      next: () => { this.toaster.success('::SuccessfullyUpdated'); this.load(); },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  unsubscribe(item: EmailCampaignDto): void {
    const run = () => {
      this.service.unsubscribe(item.id!).subscribe({
        next: () => { this.toaster.success('::SuccessfullyUpdated'); this.load(); },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
    };
    if (this.confirmation) {
      this.confirmation.warn('::UnsubscribeConfirmation', '::AreYouSure').subscribe((status) => {
        if (status === Confirmation.Status.confirm) run();
      });
      return;
    }
    run();
  }

  delete(item: EmailCampaignDto): void {
    const run = () => {
      this.service.delete(item.id!).subscribe({
        next: () => { this.toaster.success('::SuccessfullyDeleted'); this.load(); },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::DeleteFailed')),
      });
    };
    if (this.confirmation) {
      this.confirmation.warn('::AreYouSureToDelete', '::AreYouSure').subscribe((status) => {
        if (status === Confirmation.Status.confirm) run();
      });
      return;
    }
    run();
  }
}
