import { Component, computed, inject, OnDestroy, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { DocumentWorkflowComponent, WorkflowAction } from '../../shared/components/document-workflow/document-workflow.component';
import { BreadcrumbComponent } from '../../shared/components/breadcrumb/breadcrumb.component';
import { ActivityLogComponent } from '../../shared/components/activity-log/activity-log.component';
import { DocumentConnectionsComponent } from '../../shared/components/document-connections/document-connections.component';
import { FormsModule } from '@angular/forms';
import { AssetService } from '../../proxy/assets/asset.service';
import type { AssetActivityDto, AssetDto, AssetMaintenanceDto, AssetMaintenanceLogDto } from '../../proxy/assets/models';
import { AssetActivityService } from '../../proxy/assets/asset-activity.service';
import { AssetMaintenanceService } from '../../proxy/assets/asset-maintenance.service';
import { AssetMaintenanceLogService } from '../../proxy/assets/asset-maintenance-log.service';
import { AssetActivityType, assetActivityTypeOptions } from '../../proxy/assets/asset-activity-type.enum';
import { AssetStatus } from '../../proxy/assets/asset-status.enum';
import { DepreciationMethod, depreciationMethodOptions } from '../../proxy/assets/depreciation-method.enum';
import { AssetMaintenanceStatus } from '../../proxy/maintenance/asset-maintenance-status.enum';
import { todayLocalDate } from '../../shared/utils/date-defaults.util';
import { AccountService } from '../../proxy/accounting/account.service';
import type { AccountDto } from '../../proxy/accounting/models';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { StatusBadgeComponent } from '../../shared/components/status-badge/status-badge.component';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';
import { Subscription } from 'rxjs';

@Component({
  selector: 'app-asset-detail',
  standalone: true,
  imports: [CommonModule, FormsModule, RouterLink, PageModule, LocalizationPipe, DocumentWorkflowComponent, BreadcrumbComponent, ActivityLogComponent, DocumentConnectionsComponent, StatusBadgeComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <app-breadcrumb />
    <abp-page [title]="asset()?.assetName ?? ('::Asset' | abpLocalization)">
      @if (!asset()) {
        <div class="text-center py-5"><i class="fa fa-spinner fa-spin fa-2x"></i></div>
      } @else {
        <div class="row mb-3">
          <div class="col-md-8">
            <div class="card mb-3">
              <div class="card-header d-flex justify-content-between align-items-center">
                <h5 class="mb-0">{{ asset()!.assetName }}</h5>
                <app-status-badge [status]="getAssetStatusLabel(asset()!.status)" />
              </div>
              <div class="card-body">
                <div class="row g-3">
                  <div class="col-md-6"><small class="text-muted d-block">{{ '::AssetCode' | abpLocalization }}</small><strong>{{ asset()!.assetNumber ?? '—' }}</strong></div>
                  <div class="col-md-6"><small class="text-muted d-block">{{ '::AssetName' | abpLocalization }}</small><strong>{{ asset()!.assetName }}</strong></div>
                  <div class="col-md-6"><small class="text-muted d-block">{{ '::AssetCategory' | abpLocalization }}</small><strong>{{ asset()!.assetCategoryName ?? '—' }}</strong></div>
                  <div class="col-md-6"><small class="text-muted d-block">{{ '::Location' | abpLocalization }}</small><strong>{{ asset()!.location ?? '—' }}</strong></div>
                  <div class="col-md-6"><small class="text-muted d-block">{{ '::PurchaseDate' | abpLocalization }}</small><strong>{{ asset()!.purchaseDate | date:'dd/MM/yyyy' }}</strong></div>
                  @if ((asset()!.assetQuantity ?? 1) > 1) {
                    <div class="col-md-6"><small class="text-muted d-block">{{ '::Assets:AssetQuantity' | abpLocalization }}</small><strong>{{ asset()!.assetQuantity }}</strong></div>
                  }
                  <div class="col-md-6"><small class="text-muted d-block">{{ '::AvailableForUseDate' | abpLocalization }}</small><strong>{{ asset()!.availableForUseDate ? (asset()!.availableForUseDate | date:'dd/MM/yyyy') : '—' }}</strong></div>
                  <div class="col-md-4"><small class="text-muted d-block">{{ '::PurchaseAmount' | abpLocalization }}</small><strong>{{ asset()!.purchaseAmount | number:'1.2-2' }}</strong></div>
                  <div class="col-md-4"><small class="text-muted d-block">{{ '::AdditionalCost' | abpLocalization }}</small><strong>{{ asset()!.additionalCost | number:'1.2-2' }}</strong></div>
                  <div class="col-md-4"><small class="text-muted d-block">{{ '::TotalAssetCost' | abpLocalization }}</small><strong>{{ (asset()!.totalAssetCost || ((asset()!.purchaseAmount || 0) + (asset()!.additionalCost || 0))) | number:'1.2-2' }}</strong></div>
                  @if (asset()!.valueAdjustmentAmount) {
                    <div class="col-md-6"><small class="text-muted d-block">{{ '::ValueAdjustmentAmount' | abpLocalization }}</small><strong>{{ asset()!.valueAdjustmentAmount | number:'1.2-2' }}</strong></div>
                    <div class="col-md-6"><small class="text-muted d-block">{{ '::GrossAssetValue' | abpLocalization }}</small><strong>{{ asset()!.grossAssetValue | number:'1.2-2' }}</strong></div>
                  }
                  @if (asset()!.disposalDate) {
                    <div class="col-md-6"><small class="text-muted d-block">{{ '::DisposalDate' | abpLocalization }}</small><strong>{{ asset()!.disposalDate | date:'dd/MM/yyyy' }}</strong></div>
                    <div class="col-md-6"><small class="text-muted d-block">{{ '::DisposalAmount' | abpLocalization }}</small><strong>{{ (asset()!.disposalAmount ?? 0) | number:'1.2-2' }}</strong>
                      @if (asset()!.disposalJournalEntryId; as entryId) {
                        <a class="ms-2 small" [routerLink]="['/accounting/journal-entries', entryId]">{{ '::JournalEntry' | abpLocalization }}</a>
                      }
                    </div>
                  }
                  <div class="col-md-6"><small class="text-muted d-block">{{ '::BookValue' | abpLocalization }}</small>
                    <strong class="fs-5 text-primary" [class.text-danger]="(asset()!.valueAfterDepreciation ?? 0) <= 0">{{ asset()!.valueAfterDepreciation | number:'1.2-2' }}</strong>
                  </div>
                  <div class="col-md-6"><small class="text-muted d-block">{{ '::CalculateDepreciation' | abpLocalization }}</small>
                    <span class="badge" [class.bg-success]="asset()!.calculateDepreciation" [class.bg-secondary]="!asset()!.calculateDepreciation">
                      {{ asset()!.calculateDepreciation ? ('::Yes' | abpLocalization) : ('::No' | abpLocalization) }}
                    </span>
                  </div>
                  @if (asset()!.calculateDepreciation) {
                    <div class="col-md-4"><small class="text-muted d-block">{{ '::UsefulLife' | abpLocalization }}</small><strong>{{ asset()!.usefulLifeMonths }} months</strong></div>
                    <div class="col-md-4"><small class="text-muted d-block">{{ '::DepreciationRate' | abpLocalization }}</small><strong>{{ asset()!.depreciationRate }}%</strong></div>
                    <div class="col-md-4"><small class="text-muted d-block">{{ '::Frequency' | abpLocalization }}</small><strong>Every {{ asset()!.frequencyMonths }} months</strong></div>
                  }
                  @if (asset()!.notes) {
                    <div class="col-12"><small class="text-muted d-block">{{ '::Notes' | abpLocalization }}</small><div>{{ asset()!.notes }}</div></div>
                  }
                </div>
              </div>
            </div>
          </div>
          <div class="col-md-4">
            <app-document-workflow [actions]="getActions()" (actionClicked)="onAction($event)" />
            @if (asset()!.status === 0) {
              <div class="mt-2">
                <a class="btn btn-outline-secondary btn-sm w-100" [routerLink]="['/assets', asset()!.id, 'edit']">
                  <i class="fa fa-edit me-1"></i>{{ '::Edit' | abpLocalization }}
                </a>
              </div>
            }

            @if (showSellForm) {
              <div class="card mt-2">
                <div class="card-body">
                  <h6 class="card-title">{{ '::Sell' | abpLocalization }}</h6>
                  <div class="mb-2">
                    <label class="form-label">{{ '::DisposalDate' | abpLocalization }}</label>
                    <input type="date" class="form-control form-control-sm" [(ngModel)]="sellForm.disposalDate" />
                  </div>
                  <div class="mb-2">
                    <label class="form-label">{{ '::DisposalAmount' | abpLocalization }}</label>
                    <input type="number" class="form-control form-control-sm" [(ngModel)]="sellForm.amount" min="0" />
                  </div>
                  <div class="mb-2">
                    <label class="form-label">{{ '::SettlementAccount' | abpLocalization }}</label>
                    <select class="form-select form-select-sm" [(ngModel)]="sellForm.settlementAccountId">
                      <option value="">-</option>
                      @for (a of accounts; track a.id) { <option [value]="a.id">{{ a.accountName }}</option> }
                    </select>
                  </div>
                  <div class="d-flex gap-2">
                    <button class="btn btn-sm btn-success" [disabled]="isDisposing() || (sellForm.amount > 0 && !sellForm.settlementAccountId)" (click)="confirmSell()">{{ '::Confirm' | abpLocalization }}</button>
                    <button class="btn btn-sm btn-secondary" (click)="showSellForm = false">{{ '::Cancel' | abpLocalization }}</button>
                  </div>
                </div>
              </div>
            }

            @if (showDepreciationForm) {
              <div class="card mt-2">
                <div class="card-body">
                  <h6 class="card-title">{{ '::PostDepreciation' | abpLocalization }}</h6>
                  <div class="mb-2">
                    <label class="form-label" for="depreciation-date">{{ '::UpToDate' | abpLocalization }}</label>
                    <input id="depreciation-date" type="date" class="form-control form-control-sm" [(ngModel)]="depreciationDate" [max]="today" />
                    <small class="form-text text-muted">{{ '::PostDepreciationHint' | abpLocalization }}</small>
                  </div>
                  <div class="d-flex gap-2">
                    <button class="btn btn-sm btn-primary" [disabled]="!hasDepreciationDue(depreciationDate) || isPostingDepreciation()" (click)="confirmDepreciation()">{{ '::Confirm' | abpLocalization }}</button>
                    <button class="btn btn-sm btn-secondary" (click)="showDepreciationForm = false">{{ '::Cancel' | abpLocalization }}</button>
                  </div>
                </div>
              </div>
            }

            @if (showScrapForm) {
              <div class="card mt-2">
                <div class="card-body">
                  <h6 class="card-title">{{ '::Scrap' | abpLocalization }}</h6>
                  <div class="mb-2">
                    <label class="form-label" for="scrap-date">{{ '::DisposalDate' | abpLocalization }}</label>
                    <input id="scrap-date" type="date" class="form-control form-control-sm" [(ngModel)]="scrapDate" [max]="today" />
                    <small class="form-text text-muted">{{ '::ScrapHint' | abpLocalization }}</small>
                  </div>
                  <div class="d-flex gap-2">
                    <button class="btn btn-sm btn-warning" [disabled]="!scrapDate || isDisposing()" (click)="confirmScrap()">{{ '::Confirm' | abpLocalization }}</button>
                    <button class="btn btn-sm btn-secondary" (click)="showScrapForm = false">{{ '::Cancel' | abpLocalization }}</button>
                  </div>
                </div>
              </div>
            }

            @if (showSplitForm) {
              <div class="card mt-2">
                <div class="card-body">
                  <h6 class="card-title">{{ '::Assets:Split' | abpLocalization }}</h6>
                  <div class="mb-2">
                    <label class="form-label">{{ '::Assets:SplitQuantity' | abpLocalization }}</label>
                    <input type="number" class="form-control form-control-sm" [(ngModel)]="splitQty" min="1" [max]="(asset()!.assetQuantity ?? 1) - 1" />
                    <small class="form-text text-muted">{{ '::Assets:AssetQuantity' | abpLocalization }}: {{ asset()!.assetQuantity }}</small>
                  </div>
                  <div class="d-flex gap-2">
                    <button class="btn btn-sm btn-success" [disabled]="splitQty < 1 || splitQty >= (asset()!.assetQuantity ?? 1)" (click)="confirmSplit()">{{ '::Confirm' | abpLocalization }}</button>
                    <button class="btn btn-sm btn-secondary" (click)="showSplitForm = false">{{ '::Cancel' | abpLocalization }}</button>
                  </div>
                </div>
              </div>
            }
          </div>
        </div>

        @if ((asset()!.financeBooks ?? []).length > 0) {
          <div class="card mb-3">
            <div class="card-header"><h6 class="mb-0">{{ '::FinanceBooks' | abpLocalization }}</h6></div>
            <div class="card-body p-0 table-responsive">
              <table class="table table-sm mb-0">
                <thead><tr>
                  <th>{{ '::FinanceBook' | abpLocalization }}</th>
                  <th>{{ '::DepreciationMethod' | abpLocalization }}</th>
                  <th class="text-end">{{ '::UsefulLifeMonths' | abpLocalization }}</th>
                  <th class="text-end">{{ '::ExpectedValueAfterUsefulLife' | abpLocalization }}</th>
                  <th class="text-end">{{ '::BookValue' | abpLocalization }}</th>
                </tr></thead>
                <tbody>
                  @for (book of asset()!.financeBooks; track book.id) {
                    <tr>
                      <td>{{ book.financeBookName || '—' }}</td>
                      <td>{{ methodName(book.depreciationMethod) }}@if (book.depreciationMethod === 2) { ({{ book.depreciationRate }}%)}</td>
                      <td class="text-end">{{ book.usefulLifeMonths }}</td>
                      <td class="text-end">{{ book.expectedValueAfterUsefulLife | number:'1.2-2' }}</td>
                      <td class="text-end">{{ book.valueAfterDepreciation | number:'1.2-2' }}</td>
                    </tr>
                  }
                </tbody>
              </table>
            </div>
          </div>
        }

        @if (visibleSchedule().length > 0) {
          <div class="card mb-3">
            <div class="card-header d-flex justify-content-between align-items-center gap-2">
              <h6 class="mb-0">{{ '::DepreciationSchedule' | abpLocalization }}</h6>
              @if ((asset()!.financeBooks ?? []).length > 1) {
                <select class="form-select form-select-sm w-auto" [attr.aria-label]="'::FinanceBook' | abpLocalization"
                  [ngModel]="scheduleBookId()" (ngModelChange)="selectedBookId.set($event)">
                  @for (book of asset()!.financeBooks; track book.id) {
                    <option [ngValue]="book.financeBookId">{{ book.financeBookName }}</option>
                  }
                </select>
              }
            </div>
            <div class="card-body p-0">
              <table class="table table-sm mb-0">
                <thead><tr>
                  <th>#</th>
                  <th>{{ '::Date' | abpLocalization }}</th>
                  <th class="text-end">{{ '::Amount' | abpLocalization }}</th>
                  <th class="text-end">{{ '::AccumulatedDepreciation' | abpLocalization }}</th>
                  <th>{{ '::Status' | abpLocalization }}</th>
                </tr></thead>
                <tbody>
                  @for (entry of visibleSchedule(); track entry.id; let i = $index) {
                    <tr [class.table-success]="entry.isBooked">
                      <td>{{ i + 1 }}</td>
                      <td>{{ entry.scheduleDate | date:'dd/MM/yyyy' }}</td>
                      <td class="text-end">{{ entry.depreciationAmount | number:'1.2-2' }}</td>
                      <td class="text-end">{{ entry.accumulatedDepreciation | number:'1.2-2' }}</td>
                      <td>
                        @if (entry.isBooked) {
                          @if (entry.journalEntryId) {
                            <a class="badge bg-success text-decoration-none" [routerLink]="['/accounting/journal-entries', entry.journalEntryId]"><i class="fa fa-check me-1"></i>{{ '::Booked' | abpLocalization }}</a>
                          } @else {
                            <span class="badge bg-success"><i class="fa fa-check me-1"></i>{{ '::Booked' | abpLocalization }}</span>
                          }
                          @if (entry.isDisposalEntry) {
                            <span class="badge bg-light text-dark border ms-1">{{ '::UpToDisposal' | abpLocalization }}</span>
                          }
                        } @else {
                          <span class="badge bg-secondary">{{ '::Pending' | abpLocalization }}</span>
                        }
                      </td>
                    </tr>
                  }
                </tbody>
              </table>
            </div>
          </div>
        }

        <div class="card mb-3">
          <div class="card-header d-flex justify-content-between align-items-center">
            <h6 class="mb-0">{{ '::AssetActivity' | abpLocalization }}</h6>
            <button
              class="btn btn-sm btn-outline-primary"
              (click)="showActivityForm = !showActivityForm"
            >
              <i class="fa fa-plus me-1"></i>{{ '::LogActivity' | abpLocalization }}
            </button>
          </div>
          @if (showActivityForm) {
            <div class="card-body border-bottom bg-light">
              <div class="row g-2">
                <div class="col-md-3">
                  <label class="form-label small mb-1">{{ '::ActivityType' | abpLocalization }}</label>
                  <select class="form-select form-select-sm" [(ngModel)]="activityForm.activityType">
                    @for (opt of activityTypeOptions; track opt.value) {
                      <option [ngValue]="opt.value">{{ opt.key }}</option>
                    }
                  </select>
                </div>
                <div class="col-md-3">
                  <label class="form-label small mb-1">{{ '::TransactionDate' | abpLocalization }}</label>
                  <input type="date" class="form-control form-control-sm" [(ngModel)]="activityForm.transactionDate" />
                </div>
                <div class="col-md-6">
                  <label class="form-label small mb-1">{{ '::Subject' | abpLocalization }} *</label>
                  <input type="text" class="form-control form-control-sm" [(ngModel)]="activityForm.subject" />
                </div>
                <div class="col-12">
                  <label class="form-label small mb-1">{{ '::Details' | abpLocalization }}</label>
                  <input type="text" class="form-control form-control-sm" [(ngModel)]="activityForm.details" />
                </div>
                <div class="col-12 d-flex gap-2">
                  <button
                    class="btn btn-sm btn-primary"
                    [disabled]="!activityForm.subject.trim()"
                    (click)="submitAssetActivity()"
                  >
                    {{ '::Save' | abpLocalization }}
                  </button>
                  <button class="btn btn-sm btn-secondary" (click)="showActivityForm = false">
                    {{ '::Cancel' | abpLocalization }}
                  </button>
                </div>
              </div>
            </div>
          }
          <div class="card-body p-0">
            @if (assetActivities().length === 0) {
              <p class="text-muted small mb-0 p-3">{{ '::NoDataAvailable' | abpLocalization }}</p>
            } @else {
              <table class="table table-sm mb-0">
                <thead>
                  <tr>
                    <th>{{ '::TransactionDate' | abpLocalization }}</th>
                    <th>{{ '::ActivityType' | abpLocalization }}</th>
                    <th>{{ '::Subject' | abpLocalization }}</th>
                    <th>{{ '::Details' | abpLocalization }}</th>
                  </tr>
                </thead>
                <tbody>
                  @for (act of assetActivities(); track act.id) {
                    <tr>
                      <td>{{ act.transactionDate | date:'dd/MM/yyyy' }}</td>
                      <td><span class="badge bg-light text-dark border">{{ getActivityTypeLabel(act.activityType) }}</span></td>
                      <td class="fw-semibold">{{ act.subject }}</td>
                      <td class="text-muted small">{{ act.details || '-' }}</td>
                    </tr>
                  }
                </tbody>
              </table>
            }
          </div>
        </div>

        <!-- Asset Maintenance & Logs -->
        <div class="card mb-3">
          <div class="card-header d-flex justify-content-between align-items-center">
            <h6 class="mb-0"><i class="fa fa-wrench me-2"></i>{{ '::AssetMaintenance' | abpLocalization }}</h6>
            @if (assetMaintenance(); as am) {
              <span class="badge bg-info text-dark">{{ am.maintenanceTeamName || am.maintenanceManagerName }}</span>
            }
          </div>
          <div class="card-body">
            @if (!assetMaintenance() && maintenanceLogs().length === 0) {
              <p class="text-muted small mb-0">{{ '::NoMaintenanceConfigured' | abpLocalization }}</p>
            } @else {
              @if (assetMaintenance(); as am) {
                <div class="row g-2 mb-3 small">
                  <div class="col-md-6">
                    <span class="text-muted">{{ '::MaintenanceTeam' | abpLocalization }}:</span>
                    <strong class="ms-1">{{ am.maintenanceTeamName || '—' }}</strong>
                  </div>
                  <div class="col-md-6">
                    <span class="text-muted">{{ '::Tasks' | abpLocalization }}:</span>
                    <strong class="ms-1">{{ am.tasks?.length ?? 0 }}</strong>
                  </div>
                </div>
              }
              @if (maintenanceLogs().length > 0) {
                <h6 class="small fw-semibold text-muted mb-2">{{ '::MaintenanceLogs' | abpLocalization }}</h6>
                <table class="table table-sm mb-0">
                  <thead>
                    <tr>
                      <th>{{ '::MaintenanceTask' | abpLocalization }}</th>
                      <th>{{ '::DueDate' | abpLocalization }}</th>
                      <th>{{ '::CompletionDate' | abpLocalization }}</th>
                      <th>{{ '::Status' | abpLocalization }}</th>
                    </tr>
                  </thead>
                  <tbody>
                    @for (log of maintenanceLogs(); track log.id) {
                      <tr>
                        <td>{{ log.maintenanceTask || '—' }}</td>
                        <td>{{ log.dueDate ? (log.dueDate | date:'dd/MM/yyyy') : '—' }}</td>
                        <td>{{ log.completionDate ? (log.completionDate | date:'dd/MM/yyyy') : '—' }}</td>
                        <td><app-status-badge [status]="getMaintenanceStatusLabel(log.status)" /></td>
                      </tr>
                    }
                  </tbody>
                </table>
              }
            }
          </div>
        </div>

        <div class="mb-3">
          <app-document-connections documentType="Asset" [documentId]="asset()!.id!" />
        </div>

        <app-activity-log documentType="Asset" [documentId]="asset()!.id!" />
      }
    </abp-page>
  `,
})
export class AssetDetailComponent implements OnInit, OnDestroy {
  private routeSub?: Subscription;
  /** Requests for the document on screen. Dropped when the URL moves to another one. */
  private loadSub = new Subscription();
  private assetId: string | null = null;

  getAssetStatusLabel(status?: AssetStatus | number | null): string {
    return AssetStatus[status ?? AssetStatus.Draft] ?? 'Draft';
  }

  getMaintenanceStatusLabel(status?: AssetMaintenanceStatus | number | null): string {
    return AssetMaintenanceStatus[status ?? AssetMaintenanceStatus.Planned] ?? 'Planned';
  }

  private route = inject(ActivatedRoute);
  private router = inject(Router);
  private service = inject(AssetService);
  private assetActivityService = inject(AssetActivityService);
  private assetMaintenanceService = inject(AssetMaintenanceService);
  private assetMaintenanceLogService = inject(AssetMaintenanceLogService);
  private accountService = inject(AccountService);
  private companyContext = inject(CompanyContextService, { optional: true });
  private confirmation = inject(ConfirmationService);
  private toaster = inject(ToasterService);

  asset = signal<AssetDto | null>(null);
  isDisposing = signal(false);
  selectedBookId = signal<string | null>(null);
  /** The finance book on show: every book has a schedule of its own. */
  scheduleBookId = computed(() => {
    const books = this.asset()?.financeBooks ?? [];
    return (books.find(b => b.financeBookId === this.selectedBookId()) ?? books[0])?.financeBookId ?? null;
  });
  /** Rows by date. A disposed asset is not depreciated any further, so its pending rows are left out. */
  visibleSchedule = computed(() => {
    const asset = this.asset();
    const disposed = [AssetStatus.Sold, AssetStatus.Scrapped, AssetStatus.Capitalized].includes(asset?.status as AssetStatus);
    return (asset?.schedule ?? [])
      .filter(row => row.isBooked || !disposed)
      .filter(row => (asset?.financeBooks ?? []).length < 2 || row.financeBookId === this.scheduleBookId())
      .sort((a, b) => (a.scheduleDate ?? '').localeCompare(b.scheduleDate ?? ''));
  });
  assetActivities = signal<AssetActivityDto[]>([]);
  assetMaintenance = signal<AssetMaintenanceDto | null>(null);
  maintenanceLogs = signal<AssetMaintenanceLogDto[]>([]);
  activityTypeOptions = assetActivityTypeOptions;
  accounts: AccountDto[] = [];
  private allAccounts: AccountDto[] = [];
  showSellForm = false;
  sellForm = { disposalDate: todayLocalDate(), amount: 0, settlementAccountId: '' };
  readonly today = todayLocalDate();
  showDepreciationForm = false;
  depreciationDate = todayLocalDate();
  isPostingDepreciation = signal(false);
  showScrapForm = false;
  scrapDate = todayLocalDate();
  showSplitForm = false;
  splitQty = 1;
  showActivityForm = false;
  activityForm = {
    activityType: AssetActivityType.Repaired,
    transactionDate: todayLocalDate(),
    subject: '',
    details: '',
  };

  ngOnInit(): void {
    // Split opens the new asset on this same route, which keeps the component.
    this.routeSub = this.route.paramMap.subscribe((params) => {
      this.clearAsset();
      this.assetId = params.get('id');
      this.reload();
      this.reloadActivities();
      if (this.assetId) this.loadMaintenance(this.assetId);
    });
    const cid = this.asset()?.companyId || this.companyContext?.currentCompanyId?.() || undefined;
    this.accountService.getList({ companyId: cid, skipCount: 0, maxResultCount: 500, sorting: 'accountCode asc' } as any).subscribe({
      next: res => {
        this.allAccounts = res.items ?? [];
        this.refreshAccounts();
      },
      error: (err: any) => this.handleError(err),
    });
  }

  ngOnDestroy(): void {
    this.routeSub?.unsubscribe();
    this.loadSub.unsubscribe();
  }

  private clearAsset(): void {
    this.loadSub.unsubscribe();
    this.loadSub = new Subscription();
    this.asset.set(null);
    this.assetActivities.set([]);
    this.assetMaintenance.set(null);
    this.maintenanceLogs.set([]);
    this.showSellForm = false;
    this.showScrapForm = false;
    this.showDepreciationForm = false;
    this.showSplitForm = false;
    this.showActivityForm = false;
    this.activityForm = {
      activityType: AssetActivityType.Repaired,
      transactionDate: todayLocalDate(),
      subject: '',
      details: '',
    };
  }

  /** Reloads the asset in the URL, which may no longer be the one an action was started on. */
  private reload(): void {
    if (!this.assetId) return;
    this.loadSub.add(this.service.get(this.assetId).subscribe({
      next: a => {
        this.asset.set(a);
        this.refreshAccounts();
      },
      error: (err: any) => this.handleError(err),
    }));
  }

  private reloadActivities(): void {
    if (this.assetId) this.loadActivities(this.assetId);
  }

  private refreshAccounts(): void {
    const cid = this.asset()?.companyId || '';
    this.accounts = this.allAccounts.filter(
      (a: any) => !a.isGroup && (!cid || !a.companyId || a.companyId === cid)
    );
  }

  loadActivities(assetId: string): void {
    this.loadSub.add(this.assetActivityService.getListByAsset(assetId).subscribe({
      next: list => this.assetActivities.set(list ?? []),
      error: (err: any) => this.handleError(err),
    }));
  }

  loadMaintenance(assetId: string): void {
    this.loadSub.add(this.assetMaintenanceService.getByAsset(assetId).subscribe({
      next: m => this.assetMaintenance.set(m ?? null),
      error: (err: any) => { this.assetMaintenance.set(null); this.handleError(err); },
    }));
    this.loadSub.add(this.assetMaintenanceLogService.getLogsByAsset(assetId).subscribe({
      next: logs => this.maintenanceLogs.set(logs ?? []),
      error: (err: any) => { this.maintenanceLogs.set([]); this.handleError(err); },
    }));
  }

  getActivityTypeLabel(activityType: AssetActivityType | undefined): string {
    return AssetActivityType[activityType ?? AssetActivityType.Created] ?? 'Created';
  }

  submitAssetActivity(): void {
    const assetId = this.asset()?.id;
    const subject = this.activityForm.subject.trim();
    if (!assetId || !subject) return;

    this.assetActivityService
      .create({
        assetId,
        activityType: this.activityForm.activityType,
        subject,
        details: this.activityForm.details.trim() || null,
        transactionDate: this.activityForm.transactionDate,
      })
      .subscribe({
        next: () => {
          this.showActivityForm = false;
          this.activityForm.subject = '';
          this.activityForm.details = '';
          this.reloadActivities();
        },
        error: (err: any) => this.handleError(err),
      });
  }

  /** Whether a pending row falls on or before the date. */
  methodName(method?: DepreciationMethod): string {
    return depreciationMethodOptions.find(o => o.value === method)?.key ?? '';
  }

  hasDepreciationDue(asOfDate: string): boolean {
    const asset = this.asset();
    const depreciating = [
      AssetStatus.Submitted, AssetStatus.PartiallyDepreciated, AssetStatus.FullyDepreciated, AssetStatus.InMaintenance,
    ].includes(asset?.status as AssetStatus);
    return depreciating && !!asOfDate
      && (asset?.schedule ?? []).some(row => !row.isBooked && (row.scheduleDate ?? '').slice(0, 10) <= asOfDate);
  }

  getActions(): WorkflowAction[] {
    const s = this.asset()?.status;
    const actions: WorkflowAction[] = [];
    if (s === 0) actions.push({ name: 'submit', label: '::Submit', icon: 'paper-plane', color: 'primary' });
    if (this.hasDepreciationDue(todayLocalDate())) actions.push({ name: 'depreciate', label: '::PostDepreciation', icon: 'chart-line', color: 'primary' });
    if (s === 1 || s === 2 || s === 3) actions.push({ name: 'sell', label: '::Sell', icon: 'hand-holding-dollar', color: 'success' });
    if ((s === 1 || s === 2 || s === 3) && (this.asset()?.assetQuantity ?? 1) > 1) {
      actions.push({ name: 'split', label: '::Split', icon: 'code-branch', color: 'info' });
    }
    if (s === 1 || s === 2 || s === 3) actions.push({ name: 'adjust', label: '::AdjustValue', icon: 'scale-balanced', color: 'secondary' });
    if (s === 1 || s === 2 || s === 3) actions.push({ name: 'scrap', label: '::Scrap', icon: 'trash-can', color: 'warning' });
    if (s === 1 || s === 2 || s === 3) actions.push({ name: 'cancel', label: '::Cancel', icon: 'ban', color: 'danger' });
    if (s === 5) actions.push({ name: 'restore', label: '::Restore', icon: 'rotate-left', color: 'primary' });
    return actions;
  }

  onAction(name: string): void {
    const id = this.asset()!.id!;
    const today = todayLocalDate();
    switch (name) {
      case 'submit':
        this.service.submit(id).subscribe({ next: () => this.reload(), error: (err: any) => this.handleError(err) });
        break;
      case 'depreciate':
        this.depreciationDate = today;
        this.showDepreciationForm = true;
        this.showSellForm = false;
        this.showScrapForm = false;
        break;
      case 'sell':
        this.sellForm = { disposalDate: today, amount: 0, settlementAccountId: '' };
        this.showSellForm = true;
        this.showScrapForm = false;
        this.showDepreciationForm = false;
        break;
      case 'adjust':
        this.router.navigate(['/assets/value-adjustments/new'], { queryParams: { assetId: id } });
        break;
      case 'split':
        this.splitQty = 1;
        this.showSplitForm = true;
        break;
      case 'scrap':
        this.scrapDate = today;
        this.showScrapForm = true;
        this.showSellForm = false;
        this.showDepreciationForm = false;
        break;
      case 'restore':
        this.confirmation.warn('::AssetRestoreConfirmation', '::AreYouSure').subscribe(status => {
          if (status !== Confirmation.Status.confirm) return;
          this.service.restore(id).subscribe({ next: () => this.reload(), error: (err: any) => this.handleError(err) });
        });
        break;
      case 'cancel':
        this.confirmation.warn('::AssetCancelConfirmation', '::AreYouSure').subscribe(status => {
          if (status !== Confirmation.Status.confirm) return;
          this.service.cancel(id).subscribe({ next: () => this.reload(), error: (err: any) => this.handleError(err) });
        });
        break;
    }
  }

  confirmDepreciation(): void {
    const id = this.asset()!.id!;
    this.isPostingDepreciation.set(true);
    this.service.bookDepreciation(id, this.depreciationDate).subscribe({
      next: () => {
        this.isPostingDepreciation.set(false);
        this.showDepreciationForm = false;
        this.reload();
        this.reloadActivities();
      },
      error: (err: any) => {
        this.isPostingDepreciation.set(false);
        this.handleError(err);
      },
    });
  }

  confirmScrap(): void {
    const id = this.asset()!.id!;
    this.isDisposing.set(true);
    this.service.scrap(id, this.scrapDate).subscribe({
      next: () => {
        this.isDisposing.set(false);
        this.showScrapForm = false;
        this.reload();
        this.reloadActivities();
      },
      error: (err: any) => {
        this.isDisposing.set(false);
        this.handleError(err);
      },
    });
  }

  confirmSell(): void {
    const id = this.asset()!.id!;
    this.isDisposing.set(true);
    this.service.sell(id, this.sellForm.disposalDate, this.sellForm.amount, this.sellForm.settlementAccountId || null).subscribe({
      next: () => {
        this.isDisposing.set(false);
        this.showSellForm = false;
        this.reload();
      },
      error: (err: any) => {
        this.isDisposing.set(false);
        this.handleError(err);
      },
    });
  }

  confirmSplit(): void {
    const id = this.asset()!.id!;
    this.service.split(id, this.splitQty).subscribe({
      next: newAsset => {
        this.showSplitForm = false;
        if (newAsset?.id) this.router.navigate(['/assets', newAsset.id]);
        else this.reload();
      },
      error: (err: any) => this.handleError(err),
    });
  }

  private handleError(err: any): void {
    this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
  }
}
