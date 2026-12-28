import { Component, OnInit, inject, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { ConfigStateService, LocalizationPipe } from '@abp/ng.core';
import { PosOpeningService } from '../../proxy/sales/pos-opening.service';
import { PosProfileService } from '../../proxy/sales/pos-profile.service';
import { ModeOfPaymentService } from '../../proxy/accounting/mode-of-payment.service';
import type { ModeOfPaymentDto } from '../../proxy/accounting/models';
import type { PosProfileDto } from '../../proxy/sales/models';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { PaginationComponent } from '../../shared/components/pagination/pagination.component';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

interface PosOpeningDto {
  id?: string;
  companyId?: string;
  posProfileId?: string;
  userId?: string;
  openingDate?: string;
  status?: string;
  totalOpeningAmount?: number;
  posClosingEntryId?: string;
  payments?: { modeName: string; openingAmount: number }[];
}

@Component({
  selector: 'app-pos-opening-list',
  standalone: true,
  imports: [CommonModule, FormsModule, LocalizationPipe, PaginationComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <div class="container-fluid py-3">
      <div class="card">
        <div class="card-header d-flex justify-content-between align-items-center">
          <h5 class="mb-0">{{ '::PosOpeningEntries' | abpLocalization }}</h5>
          <button class="btn btn-primary btn-sm" (click)="showForm = !showForm">
            <i class="fa fa-plus me-1"></i>{{ '::OpenNewShift' | abpLocalization }}
          </button>
        </div>

        @if (showForm) {
          <div class="card-body border-bottom bg-light">
            <div class="row g-2 mb-2">
              <div class="col-md-4">
                <label class="form-label small">{{ '::PosProfile' | abpLocalization }}</label>
                <select class="form-select form-select-sm" [(ngModel)]="selectedProfileId">
                  <option value="">—</option>
                  @for (p of profiles(); track p.id) {
                    <option [value]="p.id">{{ p.profileName }}</option>
                  }
                </select>
              </div>
            </div>
            <div class="row g-2 mb-2">
              <div class="col-md-4">
                <label class="form-label small">{{ '::PaymentMode' | abpLocalization }}</label>
                <select class="form-select form-select-sm" [(ngModel)]="newPayment.modeOfPaymentId">
                  <option value="">—</option>
                  @for (m of modesOfPayment(); track m.id) {
                    <option [value]="m.id">{{ m.name }}</option>
                  }
                </select>
              </div>
              <div class="col-md-3">
                <label class="form-label small">{{ '::OpeningAmount' | abpLocalization }}</label>
                <input type="number" class="form-control form-control-sm" [(ngModel)]="newPayment.openingAmount">
              </div>
              <div class="col-md-2 d-flex align-items-end">
                <button class="btn btn-outline-secondary btn-sm" (click)="addPaymentMode()">
                  <i class="fa fa-plus"></i>
                </button>
              </div>
            </div>

            @if (pendingPayments.length > 0) {
              <div class="mb-2">
                @for (p of pendingPayments; track p.modeOfPaymentId) {
                  <span class="badge bg-info me-1">{{ modeName(p.modeOfPaymentId) }}: {{ p.openingAmount | number:'1.2-2' }}</span>
                }
              </div>
            }

            <button class="btn btn-success btn-sm" (click)="openShift()" [disabled]="pendingPayments.length === 0 || !selectedProfileId">
              <i class="fa fa-play me-1"></i>{{ '::OpenShift' | abpLocalization }}
            </button>
          </div>
        }

        <div class="card-body p-0">
          @if (entries().length === 0) {
            <div class="text-center py-5 text-muted">
              <i class="fa fa-cash-register fa-2x mb-2"></i>
              <p>{{ '::NoPosOpeningEntriesYet' | abpLocalization }}</p>
            </div>
          } @else {
            <table class="table table-hover mb-0">
              <thead>
                <tr>
                  <th>{{ '::Date' | abpLocalization }}</th>
                  <th>{{ '::Status' | abpLocalization }}</th>
                  <th class="text-end">{{ '::OpeningAmount' | abpLocalization }}</th>
                  <th>{{ '::PaymentModes' | abpLocalization }}</th>
                  <th class="text-end">{{ '::Actions' | abpLocalization }}</th>
                </tr>
              </thead>
              <tbody>
                @for (entry of entries(); track entry.id) {
                  <tr>
                    <td>{{ entry.openingDate | date:'dd/MM/yyyy' }}</td>
                    <td>
                      <span class="badge"
                        [class.bg-success]="entry.status === 'Open'"
                        [class.bg-secondary]="entry.status === 'Closed'"
                        [class.bg-danger]="entry.status === 'Cancelled'">
                        {{ entry.status }}
                      </span>
                    </td>
                    <td class="text-end">{{ entry.totalOpeningAmount | number:'1.2-2' }}</td>
                    <td>
                      @for (p of entry.payments; track p.modeName) {
                        <span class="badge bg-light text-dark me-1">{{ p.modeName }}</span>
                      }
                    </td>
                    <td class="text-end">
                      @if (entry.status === 'Open') {
                        <button class="btn btn-outline-danger btn-sm" [title]="'::Cancel' | abpLocalization" (click)="cancel(entry.id!)">
                          <i class="fa fa-ban"></i>
                        </button>
                      }
                    </td>
                  </tr>
                }
              </tbody>
            </table>
          }
        </div>

        @if (totalCount() > 20) {
          <div class="card-footer">
            <app-pagination [totalCount]="totalCount()" [pageSize]="20" [currentPage]="currentPage"
              (pageChange)="onPageChange($event)"></app-pagination>
          </div>
        }
      </div>
    </div>
  `
})
export class PosOpeningListComponent implements OnInit {
  private posOpeningService = inject(PosOpeningService);
  private posProfileService = inject(PosProfileService);
  private modeOfPaymentService = inject(ModeOfPaymentService);
  private toaster = inject(ToasterService);
  private confirmation = inject(ConfirmationService);
  private companyContext = inject(CompanyContextService);
  private configState = inject(ConfigStateService);

  entries = signal<PosOpeningDto[]>([]);
  profiles = signal<PosProfileDto[]>([]);
  modesOfPayment = signal<ModeOfPaymentDto[]>([]);
  totalCount = signal(0);
  currentPage = 0;
  showForm = false;
  selectedProfileId = '';
  newPayment = { modeOfPaymentId: '', openingAmount: 0 };
  pendingPayments: { modeOfPaymentId: string; openingAmount: number }[] = [];

  ngOnInit() {
    this.load();
    this.loadProfiles();
    this.modeOfPaymentService.getList({ skipCount: 0, maxResultCount: 200, sorting: '' }).subscribe({
      next: (res) => this.modesOfPayment.set(res.items ?? []),
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')),
    });
  }

  loadProfiles() {
    const companyId = this.companyContext.currentCompanyId() || undefined;
    this.posProfileService.getList({ companyId, skipCount: 0, maxResultCount: 200, sorting: '' } as any).subscribe({
      next: (res) => {
        const items = (res.items ?? []) as PosProfileDto[];
        this.profiles.set(companyId ? items.filter(p => p.companyId === companyId) : items);
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')),
    });
  }

  modeName(id: string): string {
    return this.modesOfPayment().find(m => m.id === id)?.name ?? id;
  }

  load() {
    const companyId = this.companyContext.currentCompanyId();
    const params: any = { maxResultCount: 20, skipCount: this.currentPage * 20 };
    if (companyId) params.companyId = companyId;

    this.posOpeningService.getList(params as any).subscribe({
      next: (res) => {
        this.entries.set((res.items ?? []) as PosOpeningDto[]);
        this.totalCount.set(res.totalCount ?? 0);
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')),
    });
  }

  addPaymentMode() {
    if (!this.newPayment.modeOfPaymentId) return;
    this.pendingPayments.push({
      modeOfPaymentId: this.newPayment.modeOfPaymentId,
      openingAmount: this.newPayment.openingAmount || 0,
    });
    this.newPayment = { modeOfPaymentId: '', openingAmount: 0 };
  }

  openShift() {
    const companyId = this.companyContext.currentCompanyId();
    if (!companyId || !this.selectedProfileId) return;

    const userId = this.configState.getOne('currentUser')?.id;
    if (!userId) {
      this.toaster.error('::AuthenticationRequired');
      return;
    }

    this.posOpeningService.create({
      companyId,
      posProfileId: this.selectedProfileId,
      userId,
      payments: this.pendingPayments.map(p => ({
        modeOfPaymentId: p.modeOfPaymentId,
        modeName: this.modeName(p.modeOfPaymentId),
        openingAmount: p.openingAmount,
      })),
    }).subscribe({
      next: () => {
        this.toaster.success('::PosShiftOpened');
        this.showForm = false;
        this.pendingPayments = [];
        this.selectedProfileId = '';
        this.load();
      }
    });
  }

  cancel(id: string) {
    this.confirmation.warn('::CancelConfirmation', '::AreYouSure').subscribe(status => {
      if (status !== Confirmation.Status.confirm) return;
      this.posOpeningService.cancel(id).subscribe({
        next: () => {
          this.toaster.success('::SuccessfullyCancelled');
          this.load();
        }
      });
    });
  }

  onPageChange(event: any) {
    this.currentPage = event.pageIndex;
    this.load();
  }
}
