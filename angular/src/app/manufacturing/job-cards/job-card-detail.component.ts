import { Component, inject, OnInit, OnDestroy, signal, computed, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { FormsModule } from '@angular/forms';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe, LocalizationService } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { JobCardService } from '../../proxy/manufacturing/job-card.service';
import type { JobCardDto, JobCardRawMaterialDto, JobCardTimeLogDto } from '../../proxy/manufacturing/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

import { BreadcrumbComponent } from '../../shared/components/breadcrumb/breadcrumb.component';
import { ActivityLogComponent } from '../../shared/components/activity-log/activity-log.component';
import { DocumentConnectionsComponent } from '../../shared/components/document-connections/document-connections.component';

/** Parses server ISO timestamp as UTC when timezone offset/Z is omitted (ERPNext b60d936545). */
export function parseJobCardUtcDate(value: string): Date {
  const trimmed = value.trim();
  if (/(?:Z|[+-]\d{2}:?\d{2})$/i.test(trimmed)) {
    return new Date(trimmed);
  }
  return new Date(`${trimmed}Z`);
}

/**
 * Computes elapsed seconds as the union of time-log intervals in UTC, summing fractional
 * seconds across merged intervals so parallel operators count once and DST shifts do not skew
 * elapsed time (ERPNext commits b60d936545, 880e4909d7).
 */
export function computeJobCardElapsedSeconds(
  timeLogs: JobCardTimeLogDto[] | undefined | null,
  nowMs: number,
  activeStartMs: number | null = null,
): number {
  const intervals: Array<[number, number]> = [];

  for (const log of timeLogs ?? []) {
    if (!log.fromTime) continue;
    const start = parseJobCardUtcDate(log.fromTime).getTime();
    const isClosed = !!log.toTime && !log.toTime.startsWith('0001-');
    const end = isClosed ? parseJobCardUtcDate(log.toTime!).getTime() : nowMs;
    if (!Number.isNaN(start) && !Number.isNaN(end) && end >= start) {
      intervals.push([start, end]);
    }
  }

  if (activeStartMs !== null && !Number.isNaN(activeStartMs) && nowMs >= activeStartMs) {
    intervals.push([activeStartMs, nowMs]);
  }

  if (intervals.length === 0) return 0;

  intervals.sort((a, b) => a[0] - b[0]);

  let elapsedSeconds = 0;
  let currentStart: number | null = null;
  let currentEnd: number | null = null;

  for (const [start, end] of intervals) {
    if (currentEnd !== null && start <= currentEnd) {
      currentEnd = Math.max(currentEnd, end);
      continue;
    }
    if (currentEnd !== null && currentStart !== null) {
      elapsedSeconds += (currentEnd - currentStart) / 1000;
    }
    currentStart = start;
    currentEnd = end;
  }

  if (currentEnd !== null && currentStart !== null) {
    elapsedSeconds += (currentEnd - currentStart) / 1000;
  }

  return Math.max(0, elapsedSeconds);
}

/**
 * Rescales Job Card raw material items in place when For Quantity changes without clearing existing rows,
 * keeping each matched row's transferredQty and flooring requiredQty at Math.max(scaledQty, transferredQty),
 * while dropping unmatched rows that have no transferred quantity (ERPNext commits 25e2944174, 28bfdc29fc, c530d6f106, 3b6942f4dd).
 */
export function rescaleJobCardRawMaterialsInPlace(
  existingRows: JobCardRawMaterialDto[] | undefined | null,
  operationRequiredItems: Array<{
    itemId?: string;
    itemCode?: string;
    itemName?: string;
    uom?: string;
    requiredQty: number;
    sourceWarehouseId?: string;
    sourceWarehouseName?: string;
    stockQty?: number;
  }>,
  newForQuantity: number,
  workOrderOrOperationQty: number,
): JobCardRawMaterialDto[] {
  const currentRows = [...(existingRows ?? [])].map(r => ({ ...r }));
  const unmatched = [...currentRows];
  const divisor = workOrderOrOperationQty > 0 ? workOrderOrOperationQty : 1;

  for (const opItem of operationRequiredItems ?? []) {
    const scaledReqQty = Math.round(((opItem.requiredQty * newForQuantity) / divisor) * 10000) / 10000;
    const matchIdx = unmatched.findIndex(r =>
      (opItem.itemId && r.itemId === opItem.itemId) ||
      (opItem.itemCode && r.itemCode === opItem.itemCode),
    );

    if (matchIdx >= 0) {
      const matched = unmatched.splice(matchIdx, 1)[0];
      const transferred = matched.transferredQty ?? 0;
      const effectiveReqQty = Math.max(scaledReqQty, transferred);
      matched.requiredQty = effectiveReqQty;
      matched.pendingQty = Math.max(0, Math.round((effectiveReqQty - transferred) * 10000) / 10000);
      matched.isAvailable = (matched.stockQty ?? 0) >= effectiveReqQty;
      continue;
    }

    currentRows.push({
      itemId: opItem.itemId,
      itemCode: opItem.itemCode,
      itemName: opItem.itemName,
      uom: opItem.uom,
      sourceWarehouseId: opItem.sourceWarehouseId,
      sourceWarehouseName: opItem.sourceWarehouseName,
      requiredQty: scaledReqQty,
      transferredQty: 0,
      pendingQty: scaledReqQty,
      stockQty: opItem.stockQty ?? 0,
      isAvailable: (opItem.stockQty ?? 0) >= scaledReqQty,
    });
  }

  for (const leftover of unmatched) {
    if (!(leftover.transferredQty && leftover.transferredQty > 0)) {
      const idx = currentRows.indexOf(leftover);
      if (idx >= 0) {
        currentRows.splice(idx, 1);
      }
    }
  }

  return currentRows;
}

export interface JobCardCompletionDialogState {
  forQuantity: number;
  completedQty: number;
  pendingQty: number;
  processLossQty: number;
  overproductionPercentage?: number;
}

export interface JobCardCompletionDialogResult {
  completedQty: number;
  pendingQty: number;
  processLossQty: number;
  error: string | null;
}

/**
 * Computes the default pending quantity shown when opening the Job Card Complete dialog
 * per ERPNext PR #64153 (<c>job_card.js</c>): deducts both <c>completedQty</c> and
 * <c>processLossQty</c> from <c>forQuantity</c>, honoring an explicit positive <c>docPendingQty</c>
 * when already recorded on the Job Card.
 */
export function computeJobCardCompletionPendingQty(
  forQuantity: number,
  completedQty: number,
  processLossQty: number,
  docPendingQty?: number | null,
  precision = 4,
): number {
  const factor = 10 ** precision;
  let pendingQty = Math.round((forQuantity - completedQty - processLossQty) * factor) / factor;
  if (docPendingQty && docPendingQty > 0) {
    pendingQty = docPendingQty;
  }
  return Math.max(0, pendingQty);
}

/**
 * Reconciles Completed / Pending / Process Loss quantities in the Job Card Complete dialog
 * per ERPNext PR #72741 (allow completed qty within overproduction percentage when no process
 * loss or pending qty exists) and PR #72805 (return early when remaining < 0 with zero process
 * loss and clamp max process loss / pending qty to >= 0 so dialog never freezes in a reset loop).
 */
export function reconcileJobCardCompletionDialog(
  changedField: 'completedQty' | 'pendingQty' | 'processLossQty',
  state: JobCardCompletionDialogState,
  precision = 4,
): JobCardCompletionDialogResult {
  const round = (v: number) => Math.round(v * 10 ** precision) / 10 ** precision;
  const canOverproduce = (state.overproductionPercentage ?? 0) > 0;
  let { completedQty, pendingQty, processLossQty } = state;
  const forQuantity = state.forQuantity;

  if (changedField === 'completedQty') {
    const remaining = round(forQuantity - completedQty - processLossQty);
    if (remaining < 0 && canOverproduce && !processLossQty) {
      return { completedQty, pendingQty: 0, processLossQty, error: null };
    }
    if (remaining < 0) {
      const maxCompleted = round(Math.max(forQuantity - processLossQty, 0));
      return {
        completedQty: maxCompleted,
        pendingQty: 0,
        processLossQty,
        error: `Completed Quantity cannot be greater than ${maxCompleted}`,
      };
    }
    return { completedQty, pendingQty: remaining, processLossQty, error: null };
  }

  if (changedField === 'pendingQty') {
    const computedLoss = round(forQuantity - completedQty - pendingQty);
    if (computedLoss < 0 && canOverproduce && !pendingQty) {
      return { completedQty, pendingQty: 0, processLossQty: 0, error: null };
    }
    if (computedLoss < 0) {
      const maxPending = round(Math.max(forQuantity - completedQty, 0));
      return {
        completedQty,
        pendingQty: 0,
        processLossQty,
        error: `Pending Quantity cannot be greater than ${maxPending}`,
      };
    }
    return { completedQty, pendingQty, processLossQty: computedLoss, error: null };
  }

  // changedField === 'processLossQty'
  const remaining = round(forQuantity - completedQty - processLossQty);
  if (remaining < 0 && !processLossQty) {
    // PR #72805: after overproduction, setting processLossQty to 0 must not loop/throw
    return { completedQty, pendingQty: 0, processLossQty: 0, error: null };
  }
  if (remaining < 0) {
    const maxLoss = round(Math.max(forQuantity - completedQty, 0));
    return {
      completedQty,
      pendingQty,
      processLossQty: 0,
      error: `Process Loss Quantity cannot be greater than ${maxLoss}`,
    };
  }
  return { completedQty, pendingQty: remaining, processLossQty, error: null };
}

@Component({
  selector: 'app-job-card-detail', standalone: true,
  imports: [BreadcrumbComponent, CommonModule, RouterModule, FormsModule, PageModule, LocalizationPipe, ActivityLogComponent, DocumentConnectionsComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::JobCards' | abpLocalization">
  <app-breadcrumb />
      @if (d) {
        <!-- Header KPIs -->
        <div class="card mb-3"><div class="card-body">
          <div class="row">
            <div class="col-md-3"><strong>{{ '::Sequence' | abpLocalization }}:</strong> #{{ d.sequenceId }}</div>
            <div class="col-md-3"><strong>{{ '::Quantity' | abpLocalization }}:</strong> {{ d.forQuantity }}</div>
            <div class="col-md-3"><strong>{{ '::CompletedQty' | abpLocalization }}:</strong> {{ d.completedQty }} / {{ d.forQuantity }}
              @if ((d.processLossQty ?? 0) > 0) {
                <span class="badge bg-warning text-dark ms-1">{{ '::ProcessLossQty' | abpLocalization }}: {{ d.processLossQty }}</span>
              }
            </div>
            <div class="col-md-3">
              <span class="badge" [ngClass]="statusClass(d.status)">{{ statusLabel(d.status) }}</span>
            </div>
          </div>
          <div class="row mt-2">
            <div class="col-md-3"><strong>{{ '::PlannedTime' | abpLocalization }}:</strong> {{ d.plannedTimeInMins }} min</div>
            <div class="col-md-3"><strong>{{ '::ActualTime' | abpLocalization }}:</strong> {{ d.totalTimeInMins | number:'1.0-0' }} min</div>
            <div class="col-md-3">@if (d.startedAt) { <strong>{{ '::Started' | abpLocalization }}:</strong> {{ d.startedAt | date:'dd/MM/yyyy HH:mm' }} }</div>
            <div class="col-md-3">@if (d.completedAt) { <strong>{{ '::Completed' | abpLocalization }}:</strong> {{ d.completedAt | date:'dd/MM/yyyy HH:mm' }} }</div>
          </div>
          <!-- Progress bar -->
          <div class="mt-2">
            <div class="progress" style="height: 8px;">
              <div class="progress-bar" [ngClass]="progressBarClass()" [style.width.%]="progressPct()"></div>
            </div>
            <small class="text-muted">{{ progressPct() | number:'1.0-0' }}% {{ '::Completed' | abpLocalization }}</small>
          </div>
        </div></div>

        <!-- LIVE TIMER — visible when Work In Progress (status=1) and actively timing -->
        @if (d.status === 1 && timerRunning()) {
          <div class="card mb-3 border-primary"><div class="card-body text-center">
            <div class="d-flex align-items-center justify-content-center gap-3">
              <i class="fa fa-stopwatch fa-2x text-primary"></i>
              <div>
                <div class="fs-1 fw-bold font-monospace text-primary">{{ timerDisplay() }}</div>
                <small class="text-muted">{{ '::ElapsedTime' | abpLocalization }}</small>
              </div>
            </div>
            <div class="mt-3 d-flex gap-2 justify-content-center">
              <button class="btn btn-success" (click)="stopTimerAndComplete()">
                <i class="fa fa-check me-1"></i>{{ '::Complete' | abpLocalization }}
              </button>
              <button class="btn btn-warning" (click)="stopTimerAndHold()">
                <i class="fa fa-pause me-1"></i>{{ '::Hold' | abpLocalization }}
              </button>
            </div>
          </div></div>
        }

        <!-- Completion qty prompt — records the time log (from d.startedAt or the live timer's
             start, to now) before completing. Shown whenever a Complete is in progress, whether
             or not the live client-side timer happens to be running (e.g. after a page reload
             while Work In Progress, timerRunning resets but the job card is still WIP). -->
        @if (d.status === 1 && showCompletionQty()) {
          <div class="card mb-3 border-success"><div class="card-body">
            <div class="row g-3 align-items-end">
              <div class="col-md-4">
                <label class="form-label mb-1">{{ '::CompletedQtyThisRun' | abpLocalization }}</label>
                <div class="input-group input-group-sm">
                  <input type="number" class="form-control"
                    [(ngModel)]="completionQtyInput" (ngModelChange)="onCompletionFieldChange('completedQty')" [min]="0" step="1">
                  <span class="input-group-text">/ {{ remainingQty() }} {{ '::Remaining' | abpLocalization }}</span>
                </div>
              </div>
              <div class="col-md-3">
                <label class="form-label mb-1">{{ '::ProcessLossQty' | abpLocalization }}</label>
                <input type="number" class="form-control form-control-sm"
                  [(ngModel)]="processLossQtyInput" (ngModelChange)="onCompletionFieldChange('processLossQty')" [min]="0" step="1">
              </div>
              <div class="col-md-5 d-flex gap-2 flex-wrap">
                <button class="btn btn-outline-primary btn-sm" [disabled]="!canSubmitCompletionRun()" (click)="recordTimeLogOnly()">
                  <i class="fa fa-clock me-1"></i>{{ '::LogPartialRun' | abpLocalization }}
                </button>
                <button class="btn btn-success btn-sm" [disabled]="!canSubmitCompletionRun()" (click)="recordTimeLogAndComplete()">
                  <i class="fa fa-check me-1"></i>{{ '::Confirm' | abpLocalization }}
                </button>
                <button class="btn btn-outline-secondary btn-sm" (click)="cancelCompletionPrompt()">
                  {{ '::Cancel' | abpLocalization }}
                </button>
              </div>
            </div>
            @if (completionError()) {
              <div class="text-danger small mt-2">{{ completionError() }}</div>
            }
          </div></div>
        }

        <!-- Workflow Actions — when NOT timing and NOT already prompting for completion qty -->
        @if (!timerRunning() && !showCompletionQty()) {
          @if (d.status !== 3 && d.status !== 5) {
            <div class="card mb-3"><div class="card-body">
              <div class="d-flex gap-2 flex-wrap">
                @if ((d.status === 0 || d.status === 2 || d.status === 6) && hasRemainingQty()) {
                  <button class="btn btn-primary" (click)="startTimer()">
                    <i class="fa fa-play me-1"></i>{{ '::Start' | abpLocalization }}
                  </button>
                }
                @if (d.status === 1) {
                  @if (hasRemainingQty()) {
                    <button class="btn btn-primary" (click)="startTimer()">
                      <i class="fa fa-stopwatch me-1"></i>{{ '::StartTimer' | abpLocalization }}
                    </button>
                  }
                  <button class="btn btn-success" (click)="stopTimerAndComplete()">
                    <i class="fa fa-check me-1"></i>{{ '::Complete' | abpLocalization }}
                  </button>
                  @if (hasRemainingQty()) {
                    <button class="btn btn-warning" (click)="action('hold')">
                      <i class="fa fa-pause me-1"></i>{{ '::Hold' | abpLocalization }}
                    </button>
                  }
                }
                @if (d.status === 4) {
                  <button class="btn btn-info" (click)="resumeAndStartTimer()">
                    <i class="fa fa-play me-1"></i>{{ '::Resume' | abpLocalization }}
                  </button>
                }
                <button class="btn btn-outline-primary" (click)="createMaterialRequest()">
                  <i class="fa fa-file-invoice me-1"></i>{{ '::CreateMaterialRequest' | abpLocalization }}
                </button>
                <button class="btn btn-outline-secondary" (click)="createMaterialTransfer()">
                  <i class="fa fa-dolly me-1"></i>{{ '::MaterialTransfer' | abpLocalization }}
                </button>
                @if (d.finishedGoodItemId || d.semiFgBomId) {
                  <button class="btn btn-outline-info" (click)="createSemiFgStockEntry()">
                    <i class="fa fa-boxes-packing me-1"></i>{{ '::SemiFgStockEntry' | abpLocalization }}
                  </button>
                }
                <button class="btn btn-outline-success" (click)="createQualityInspection()">
                  <i class="fa fa-clipboard-check me-1"></i>{{ '::QualityInspection' | abpLocalization }}
                </button>
                <button class="btn btn-outline-danger" (click)="action('cancel')">
                  <i class="fa fa-ban me-1"></i>{{ '::Cancel' | abpLocalization }}
                </button>
              </div>
            </div></div>
          } @else if (d.status === 3) {
            <div class="card mb-3"><div class="card-body">
              <div class="d-flex gap-2 flex-wrap">
                <button class="btn btn-outline-danger" (click)="action('cancel')">
                  <i class="fa fa-ban me-1"></i>{{ '::Cancel' | abpLocalization }}
                </button>
              </div>
            </div></div>
          }
        }

        <!-- Raw Materials Table -->
        @if (rawMaterials().length > 0) {
          <div class="card mb-3"><div class="card-body">
            <h6><i class="fa fa-boxes-stacked me-2"></i>{{ '::RawMaterials' | abpLocalization }}
              <span class="badge bg-secondary ms-2">{{ rawMaterials().length }}</span>
            </h6>
            <div class="table-responsive">
              <table class="table table-sm table-hover mb-0">
                <thead><tr>
                  <th>{{ '::Item' | abpLocalization }}</th>
                  <th>{{ '::Warehouse' | abpLocalization }}</th>
                  <th>{{ '::UOM' | abpLocalization }}</th>
                  <th class="text-end">{{ '::RequiredQty' | abpLocalization }}</th>
                  <th class="text-end">{{ '::TransferredQty' | abpLocalization }}</th>
                  <th class="text-end">{{ '::PendingQty' | abpLocalization }}</th>
                  <th class="text-end">{{ '::AvailableStock' | abpLocalization }}</th>
                  <th class="text-center">{{ '::Status' | abpLocalization }}</th>
                </tr></thead>
                <tbody>
                  @for (m of rawMaterials(); track m.itemId ?? $index) {
                    <tr>
                      <td>
                        <div class="fw-semibold">{{ m.itemName || m.itemCode }}</div>
                        @if (m.itemCode && m.itemName) {
                          <small class="text-muted font-monospace">{{ m.itemCode }}</small>
                        }
                      </td>
                      <td>{{ m.sourceWarehouseName || '—' }}</td>
                      <td>{{ m.uom || '—' }}</td>
                      <td class="text-end">{{ m.requiredQty | number:'1.2-2' }}</td>
                      <td class="text-end">{{ m.transferredQty | number:'1.2-2' }}</td>
                      <td class="text-end">{{ m.pendingQty | number:'1.2-2' }}</td>
                      <td class="text-end">{{ m.stockQty | number:'1.2-2' }}</td>
                      <td class="text-center">
                        <span class="badge" [class.bg-success]="m.isAvailable" [class.bg-danger]="!m.isAvailable">
                          {{ (m.isAvailable ? '::Available' : '::Shortage') | abpLocalization }}
                        </span>
                      </td>
                    </tr>
                  }
                </tbody>
              </table>
            </div>
          </div></div>
        }

        <!-- Time Logs Table -->
        @if ((d.timeLogs ?? []).length > 0) {
          <div class="card mb-3"><div class="card-body">
            <h6><i class="fa fa-clock me-2"></i>{{ '::TimeLogs' | abpLocalization }}
              <span class="badge bg-secondary ms-2">{{ d.timeLogs!.length }}</span>
            </h6>
            <table class="table table-sm table-hover">
              <thead><tr>
                <th>{{ '::From' | abpLocalization }}</th>
                <th>{{ '::To' | abpLocalization }}</th>
                <th class="text-end">{{ '::Minutes' | abpLocalization }}</th>
                <th class="text-end">{{ '::CompletedQty' | abpLocalization }}</th>
              </tr></thead>
              <tbody>
                @for (log of d.timeLogs; track log.id) {
                  <tr>
                    <td>{{ log.fromTime | date:'dd/MM HH:mm' }}</td>
                    <td>{{ log.toTime | date:'dd/MM HH:mm' }}</td>
                    <td class="text-end fw-bold">{{ log.timeInMins | number:'1.0-0' }}</td>
                    <td class="text-end">{{ log.completedQty }}</td>
                  </tr>
                }
              </tbody>
              <tfoot><tr class="table-light fw-bold">
                <td colspan="2">{{ '::Total' | abpLocalization }}</td>
                <td class="text-end">{{ d.totalTimeInMins | number:'1.0-0' }} min</td>
                <td class="text-end">{{ d.completedQty }}</td>
              </tr></tfoot>
            </table>
          </div></div>
        }

        <!-- Efficiency Metrics — visible for completed or in-progress JCs with time data -->
        @if (d.totalTimeInMins && d.totalTimeInMins > 0 && d.plannedTimeInMins && d.plannedTimeInMins > 0) {
          <div class="card mb-3"><div class="card-body">
            <h6><i class="fa fa-chart-simple me-2"></i>{{ '::EfficiencyMetrics' | abpLocalization }}</h6>
            <div class="row text-center">
              <div class="col-md-4">
                <div class="fs-4 fw-bold" [ngClass]="efficiencyColor()">{{ timeEfficiency() | number:'1.0-0' }}%</div>
                <small class="text-muted">{{ '::TimeEfficiency' | abpLocalization }}</small>
              </div>
              <div class="col-md-4">
                <div class="fs-4 fw-bold">{{ qtyPerHour() | number:'1.1-1' }}</div>
                <small class="text-muted">{{ '::QtyPerHour' | abpLocalization }}</small>
              </div>
              <div class="col-md-4">
                <div class="fs-4 fw-bold" [ngClass]="d.totalTimeInMins > d.plannedTimeInMins ? 'text-danger' : 'text-success'">
                  {{ overtimeMinutes() | number:'1.0-0' }} min
                </div>
                <small class="text-muted">{{ overtimeMinutes() >= 0 ? ('::Overtime' | abpLocalization) : ('::UnderTime' | abpLocalization) }}</small>
              </div>
            </div>
          </div></div>
        }

        <app-document-connections [documentType]="'JobCard'" [documentId]="d.id!" />

        <app-activity-log documentType="JobCard" [documentId]="d.id!" />
      }
    </abp-page>
  `,
})
export class JobCardDetailComponent implements OnInit, OnDestroy {
  private route = inject(ActivatedRoute);
  private router = inject(Router);
  private service = inject(JobCardService);
  private toaster = inject(ToasterService);
  private confirmation = inject(ConfirmationService);
  private l = inject(LocalizationService);
  d: JobCardDto | null = null;
  rawMaterials = signal<JobCardRawMaterialDto[]>([]);

  // Timer state
  timerRunning = signal(false);
  timerStartTime = signal<Date | null>(null);
  elapsedSeconds = signal(0);
  showCompletionQty = signal(false);
  completionQtyInput = 0;
  processLossQtyInput = 0;
  completionError = signal<string | null>(null);
  private timerInterval: ReturnType<typeof setInterval> | null = null;

  // Computed display values
  timerDisplay = computed(() => {
    const s = this.elapsedSeconds();
    const hrs = Math.floor(s / 3600);
    const mins = Math.floor((s % 3600) / 60);
    const secs = Math.floor(s % 60);
    return `${hrs.toString().padStart(2, '0')}:${mins.toString().padStart(2, '0')}:${secs.toString().padStart(2, '0')}`;
  });

  progressPct = computed(() => {
    if (!this.d?.forQuantity || this.d.forQuantity === 0) return 0;
    return Math.min(100, ((this.d.completedQty ?? 0) / this.d.forQuantity) * 100);
  });

  ngOnInit() { this.load(); }

  ngOnDestroy() { this.clearTimer(); }

  load() {
    const id = this.route.snapshot.paramMap.get('id')!;
    this.service.get(id).subscribe({
      next: (r) => {
        this.d = r;
        if (r.status === 1) {
          const openLog = (r.timeLogs ?? []).find(t => t.fromTime && (!t.toTime || t.toTime.startsWith('0001-')));
          const activeIso = openLog?.fromTime ?? r.startedAt;
          if (activeIso) {
            const startDate = this.parseServerUtcDate(activeIso);
            if (!this.timerRunning()) {
              this.beginClientTimer(startDate);
            } else {
              this.timerStartTime.set(startDate);
              this.updateElapsedSeconds();
            }
          }
        } else if (this.timerRunning()) {
          this.clearTimer();
        }
      },
      error: (err: any) => this.handleError(err),
    });
    this.service.getRawMaterials(id).subscribe({
      next: (mats) => this.rawMaterials.set(mats ?? []),
      error: (err: any) => {
        this.rawMaterials.set([]);
        this.handleError(err);
      },
    });
  }

  private handleError(err: any): void {
    this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
  }

  /** True while completed + process loss quantity is still below quantity to manufacture (ERPNext commit de98c513af). */
  /** Per ERPNext PR #64193: remaining qty accounts for both completedQty and processLossQty. */
  remainingQty(): number {
    if (!this.d) return 0;
    const accountedQty = Math.round(((this.d.completedQty ?? 0) + (this.d.processLossQty ?? 0)) * 10000) / 10000;
    return Math.max(0, Math.round(((this.d.forQuantity ?? 0) - accountedQty) * 10000) / 10000);
  }

  hasRemainingQty(): boolean {
    return this.remainingQty() > 0;
  }

  /** Start the live timer (begins tracking elapsed time client-side) */
  startTimer(): void {
    if (this.d?.status === 0 || this.d?.status === 2 || this.d?.status === 6) {
      // If Open / MaterialTransferred / PartiallyTransferred, first call backend to Start, then begin timer
      const id = this.route.snapshot.paramMap.get('id')!;
      this.service.start(id).subscribe({
        next: () => {
          this.load();
          this.beginClientTimer();
        },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
    } else {
      // Already WIP, just start client timer for this time log
      this.beginClientTimer();
    }
  }

  /** Resume from On Hold + start timer */
  resumeAndStartTimer(): void {
    const id = this.route.snapshot.paramMap.get('id')!;
    this.service.resume(id).subscribe({
      next: () => {
        this.load();
        this.beginClientTimer();
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  createMaterialRequest(): void {
    const id = this.route.snapshot.paramMap.get('id')!;
    (this.service as any).createMaterialRequest(id).subscribe({
      next: () => {
        this.toaster.success(this.l.instant('::MaterialRequestCreated'));
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  createMaterialTransfer(): void {
    const id = this.route.snapshot.paramMap.get('id')!;
    (this.service as any).createMaterialTransfer(id).subscribe({
      next: () => {
        this.toaster.success(this.l.instant('::MaterialTransferCreated'));
        this.load();
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  createSemiFgStockEntry(): void {
    const id = this.route.snapshot.paramMap.get('id')!;
    this.service.createStockEntryForSemiFgItem(id).subscribe({
      next: entry => {
        this.toaster.success(this.l.instant('::SuccessfullyCreated'));
        if (entry?.id) {
          this.router.navigate(['/inventory/stock-entries', entry.id]);
        } else {
          this.load();
        }
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  /**
   * Navigates to a new In-Process Quality Inspection for this Job Card.
   * Per ERPNext commit 5929c470b4: inspects the operation's semi-finished good
   * (`finishedGoodItemId`) when present, else falls back to the Work Order's `productionItemId`.
   */
  createQualityInspection(): void {
    const id = this.d?.id ?? this.route.snapshot.paramMap.get('id');
    const itemId = this.d?.finishedGoodItemId || this.d?.productionItemId || undefined;
    this.router.navigate(['/inventory/quality-inspections/new'], {
      queryParams: {
        referenceType: 'JobCard',
        referenceId: id || undefined,
        itemId,
        inspectionType: 2,
      },
    });
  }

  /** Stop timer and record completion (adds time log via backend) */
  stopTimerAndComplete(): void {
    this.showCompletionQty.set(true);
    // If user already set qty, proceed; otherwise pre-fill from backend completion defaults
    if (this.completionQtyInput > 0) {
      this.recordTimeLogAndComplete();
      return;
    }
    const id = this.route.snapshot.paramMap.get('id');
    if (id && this.service.getCompletionDefaults) {
      this.service.getCompletionDefaults(id).subscribe({
        next: defaults => {
          if (this.completionQtyInput <= 0 && (defaults.defaultCompletedQty ?? 0) > 0) {
            this.completionQtyInput = defaults.defaultCompletedQty!;
          }
        },
        error: (err: any) => this.handleError(err),
      });
    }
  }

  /** Reconciles completed & process loss inputs via ERPNext PR #72741/#72805 dialog guard. */
  onCompletionFieldChange(field: 'completedQty' | 'processLossQty'): void {
    const remaining = this.remainingQty();
    const res = reconcileJobCardCompletionDialog(field, {
      forQuantity: remaining,
      completedQty: Number(this.completionQtyInput) || 0,
      pendingQty: Math.max(0, remaining - (Number(this.completionQtyInput) || 0) - (Number(this.processLossQtyInput) || 0)),
      processLossQty: Number(this.processLossQtyInput) || 0,
    });
    this.completionQtyInput = res.completedQty;
    this.processLossQtyInput = res.processLossQty;
    this.completionError.set(res.error);
  }

  canSubmitCompletionRun(): boolean {
    return !this.completionError() && ((Number(this.completionQtyInput) || 0) > 0 || (Number(this.processLossQtyInput) || 0) > 0);
  }

  cancelCompletionPrompt(): void {
    this.showCompletionQty.set(false);
    this.completionError.set(null);
    this.processLossQtyInput = 0;
  }

  /** Logs a partial production run time log (and optional process loss) while keeping Job Card WIP. */
  recordTimeLogOnly(): void {
    if (!this.canSubmitCompletionRun()) return;
    const id = this.route.snapshot.paramMap.get('id')!;
    const toTime = new Date();
    const fromTime = this.timerStartTime()
      ?? (this.d?.startedAt ? this.parseServerUtcDate(this.d.startedAt) : toTime);
    this.clearTimer();

    const lossQty = Number(this.processLossQtyInput) || 0;
    this.service.addTimeLog(id, {
      fromTime: fromTime.toISOString(),
      toTime: toTime.toISOString(),
      completedQty: Number(this.completionQtyInput) || 0,
      processLossQty: lossQty > 0 ? lossQty : undefined,
    }).subscribe({
      next: () => {
        this.toaster.success(this.l.instant('::SuccessfullyUpdated'));
        this.showCompletionQty.set(false);
        this.completionQtyInput = 0;
        this.processLossQtyInput = 0;
        this.completionError.set(null);
        this.load();
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  /** Called when user confirms completion qty */
  recordTimeLogAndComplete(): void {
    const id = this.route.snapshot.paramMap.get('id')!;
    const toTime = new Date();
    // Prefer the live timer's own start; fall back to the job card's server-recorded start
    // (covers the page-reload case, where the client timerStartTime signal has reset but the
    // job card is still Work In Progress), then to "now" as a last resort so the log is never
    // rejected for an invalid range.
    const fromTime = this.timerStartTime()
      ?? (this.d?.startedAt ? this.parseServerUtcDate(this.d.startedAt) : toTime);
    this.clearTimer();

    // JobCard.CompletedQty is derived entirely from the sum of its time logs (see
    // JobCard.AddTimeLog) and CompleteAsync itself takes no qty/time input — so unless this log
    // is recorded first, completedQty stays 0 forever and Work Order produced qty (which bottle-
    // necks across job cards' CompletedQty) never advances from job-card-driven completion.
    const lossQty = Number(this.processLossQtyInput) || 0;
    this.service.addTimeLog(id, {
      fromTime: fromTime.toISOString(),
      toTime: toTime.toISOString(),
      completedQty: Number(this.completionQtyInput) || 0,
      processLossQty: lossQty > 0 ? lossQty : undefined,
    }).subscribe({
      next: () => {
        this.service.complete(id).subscribe({
          next: () => {
            this.toaster.success(this.l.instant('::SuccessfullyCompleted'));
            this.showCompletionQty.set(false);
            this.completionQtyInput = 0;
            this.processLossQtyInput = 0;
            this.completionError.set(null);
            this.load();
          },
          error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
        });
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  /** Stop timer and put on hold */
  stopTimerAndHold(): void {
    const id = this.route.snapshot.paramMap.get('id')!;
    this.clearTimer();
    this.service.hold(id).subscribe({
      next: () => {
        this.toaster.success(this.l.instant('::SuccessfullyPaused'));
        this.load();
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  private beginClientTimer(startDate?: Date): void {
    this.timerRunning.set(true);
    this.timerStartTime.set(startDate ?? new Date());
    this.updateElapsedSeconds();
    this.completionQtyInput = Math.max(
      1,
      computeJobCardCompletionPendingQty(
        this.d?.forQuantity ?? 1,
        this.d?.completedQty ?? 0,
        this.d?.processLossQty ?? 0,
      ),
    );
    if (this.timerInterval) {
      clearInterval(this.timerInterval);
    }
    this.timerInterval = setInterval(() => this.updateElapsedSeconds(), 1000);
  }

  private updateElapsedSeconds(): void {
    const start = this.timerStartTime();
    this.elapsedSeconds.set(computeJobCardElapsedSeconds(
      this.d?.timeLogs,
      Date.now(),
      start ? start.getTime() : null,
    ));
  }

  private clearTimer(): void {
    if (this.timerInterval) {
      clearInterval(this.timerInterval);
      this.timerInterval = null;
    }
    this.timerRunning.set(false);
    this.elapsedSeconds.set(0);
    this.timerStartTime.set(null);
  }

  action(type: string) {
    const id = this.route.snapshot.paramMap.get('id')!;
    const execute = () => {
      const actions: Record<string, (id: string) => any> = {
        start: (i) => this.service.start(i),
        complete: (i) => this.service.complete(i),
        cancel: (i) => this.service.cancel(i),
        hold: (i) => this.service.hold(i),
        resume: (i) => this.service.resume(i),
      };
      (actions[type]?.(id) ?? this.service.get(id)).subscribe({
        next: () => {
          this.toaster.success(this.l.instant(type === 'cancel' ? '::SuccessfullyCancelled' : '::SuccessfullyUpdated'));
          this.load();
        },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
    };
    if (type === 'cancel') {
      this.confirmation.warn('::CancelConfirmation', '::AreYouSure').subscribe((status) => {
        if (status !== Confirmation.Status.confirm) return;
        execute();
      });
      return;
    }
    execute();
  }

  // Efficiency calculations
  timeEfficiency(): number {
    if (!this.d?.plannedTimeInMins || this.d.plannedTimeInMins === 0) return 0;
    return (this.d.plannedTimeInMins / (this.d.totalTimeInMins || 1)) * 100;
  }

  qtyPerHour(): number {
    if (!this.d?.totalTimeInMins || this.d.totalTimeInMins === 0) return 0;
    return ((this.d.completedQty ?? 0) / this.d.totalTimeInMins) * 60;
  }

  overtimeMinutes(): number {
    return (this.d?.totalTimeInMins ?? 0) - (this.d?.plannedTimeInMins ?? 0);
  }

  efficiencyColor(): string {
    const eff = this.timeEfficiency();
    if (eff >= 90) return 'text-success';
    if (eff >= 70) return 'text-warning';
    return 'text-danger';
  }

  progressBarClass(): string {
    const pct = this.progressPct();
    if (pct >= 100) return 'bg-success';
    if (pct > 0) return 'bg-primary';
    return 'bg-secondary';
  }

  statusLabel(s: number | undefined) {
    return ['Open', 'Work In Progress', 'Material Transferred', 'Completed', 'On Hold', 'Cancelled', 'Partially Transferred'][s ?? 0] ?? 'Open';
  }
  statusClass(s: number | undefined) {
    return ['bg-secondary', 'bg-primary', 'bg-info', 'bg-success', 'bg-warning', 'bg-danger', 'bg-info text-dark'][s ?? 0] ?? 'bg-secondary';
  }

  /** Parses server ISO timestamp as UTC when timezone offset/Z is omitted (PR #66764 browser/server parity). */
  private parseServerUtcDate(value: string): Date {
    return parseJobCardUtcDate(value);
  }

  /**
   * Updates rawMaterials in place when For Quantity changes without clearing existing rows
   * (ERPNext commits 28bfdc29fc, 25e2944174, c530d6f106, 3b6942f4dd).
   */
  onForQuantityChange(
    newForQuantity: number,
    workOrderOrOperationQty: number,
    operationRequiredItems: Array<{
      itemId?: string;
      itemCode?: string;
      itemName?: string;
      uom?: string;
      requiredQty: number;
      sourceWarehouseId?: string;
      sourceWarehouseName?: string;
      stockQty?: number;
    }>,
  ): void {
    if (this.d) {
      this.d = { ...this.d, forQuantity: newForQuantity };
    }
    this.rawMaterials.set(
      rescaleJobCardRawMaterialsInPlace(
        this.rawMaterials(),
        operationRequiredItems,
        newForQuantity,
        workOrderOrOperationQty,
      ),
    );
  }
}
