import { Component, inject, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, RouterModule } from '@angular/router';
import { LocalizationPipe, LocalizationService } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { PageModule } from '@abp/ng.components/page';
import { BreadcrumbComponent } from '../../shared/components/breadcrumb/breadcrumb.component';
import { DocumentConnectionsComponent } from '../../shared/components/document-connections/document-connections.component';
import { ActivityLogComponent } from '../../shared/components/activity-log/activity-log.component';
import { SupplierScorecardService } from '../../proxy/purchasing/supplier-scorecard.service';
import type { ScorecardDto, ScorecardPeriodDto, ScorecardStandingDto } from '../../proxy/purchasing/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-supplier-scorecard-detail',
  standalone: true,
  imports: [CommonModule, FormsModule, RouterModule, PageModule, BreadcrumbComponent, DocumentConnectionsComponent, ActivityLogComponent, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <app-breadcrumb />
    <abp-page [title]="scorecard?.supplierName || scorecard?.currentStanding || ('::SupplierScorecard' | abpLocalization)">
      @if (isLoading) {
        <div class="text-center py-5"><i class="fa fa-spinner fa-spin fa-2x"></i></div>
      } @else if (scorecard) {
        <div class="row g-3 mb-4">
          <div class="col-md-4">
            <div class="card text-center h-100"><div class="card-body">
              <div class="text-muted small">{{ '::CurrentScore' | abpLocalization }}</div>
              <div class="fs-2 fw-bold" [class]="(scorecard.score ?? 0) >= 70 ? 'text-success' : (scorecard.score ?? 0) >= 40 ? 'text-warning' : 'text-danger'">
                {{ scorecard.score | number:'1.1-1' }}
              </div>
              <div class="text-muted small">{{ '::OutOf100' | abpLocalization }}</div>
              @if (!showScoreOverride) {
                <button type="button" class="btn btn-outline-secondary btn-sm mt-2" (click)="openScoreOverride()">
                  <i class="fa fa-sliders me-1"></i>{{ '::OverrideScore' | abpLocalization }}
                </button>
              } @else {
                <div class="input-group input-group-sm mt-2">
                  <input type="number" min="0" max="100" step="0.1" class="form-control" [(ngModel)]="overrideScore" />
                  <button type="button" class="btn btn-success" [disabled]="isUpdatingScore || overrideScore === null" (click)="saveScoreOverride()">
                    <i class="fa fa-check"></i>
                  </button>
                  <button type="button" class="btn btn-outline-secondary" (click)="showScoreOverride = false">
                    <i class="fa fa-times"></i>
                  </button>
                </div>
              }
            </div></div>
          </div>
          <div class="col-md-4">
            <div class="card text-center h-100"><div class="card-body">
              <div class="text-muted small">{{ '::PeriodType' | abpLocalization }}</div>
              <div class="fs-5 fw-bold">{{ scorecard.periodType }}</div>
            </div></div>
          </div>
          <div class="col-md-4">
            <div class="card text-center h-100"><div class="card-body">
              <div class="text-muted small">{{ '::Enforcement' | abpLocalization }}</div>
              @if (preventPurchaseOrders) {
                <span class="badge bg-danger me-1">{{ '::BlocksPO' | abpLocalization }}</span>
              }
              @if (preventRfqs) {
                <span class="badge bg-danger me-1">{{ '::BlocksRFQ' | abpLocalization }}</span>
              }
              @if (!preventPurchaseOrders && !preventRfqs) {
                <span class="badge bg-success">{{ '::NoRestrictions' | abpLocalization }}</span>
              }
            </div></div>
          </div>
        </div>

        <div class="card mb-4"><div class="card-header"><h6 class="mb-0">{{ '::StandingBands' | abpLocalization }}</h6></div>
          <div class="card-body p-0">
            <table class="table table-hover mb-0">
              <thead><tr>
                <th>{{ '::Grade' | abpLocalization }}</th>
                <th>{{ '::Range' | abpLocalization }}</th>
                <th>{{ '::PreventPO' | abpLocalization }}</th>
                <th>{{ '::PreventRFQ' | abpLocalization }}</th>
              </tr></thead>
              <tbody>
                @for (s of scorecard.standings; track s.name) {
                  <tr [class]="isCurrentStanding(s) ? 'table-active' : ''">
                    <td><strong>{{ s.name }}</strong> @if (isCurrentStanding(s)) { <i class="fa fa-arrow-left ms-1 text-primary"></i> }</td>
                    <td>{{ s.minScore }} – {{ s.maxScore }}</td>
                    <td>@if (s.preventPos) { <i class="fa fa-ban text-danger"></i> } @else { <i class="fa fa-check text-success"></i> }</td>
                    <td>@if (s.preventRfqs) { <i class="fa fa-ban text-danger"></i> } @else { <i class="fa fa-check text-success"></i> }</td>
                  </tr>
                }
              </tbody>
            </table>
          </div>
        </div>

        <div class="card mb-4"><div class="card-header"><h6 class="mb-0">{{ '::EvaluationCriteria' | abpLocalization }}</h6></div>
          <div class="card-body p-0">
            <table class="table table-hover mb-0">
              <thead><tr><th>{{ '::Criteria' | abpLocalization }}</th><th class="text-end">{{ '::Weight' | abpLocalization }}</th><th class="text-end">{{ '::MaxScore' | abpLocalization }}</th></tr></thead>
              <tbody>
                @for (c of scorecard.criteria; track c.name) {
                  <tr>
                    <td>{{ c.name }}</td>
                    <td class="text-end">{{ c.weight }}%</td>
                    <td class="text-end">{{ c.maxScore }}</td>
                  </tr>
                }
              </tbody>
            </table>
          </div>
        </div>

        <div class="card mb-4">
          <div class="card-header d-flex justify-content-between align-items-center">
            <h6 class="mb-0">{{ '::SubmitPeriodEvaluation' | abpLocalization }}</h6>
            <button type="button" class="btn btn-primary btn-sm" (click)="showSubmitPanel = !showSubmitPanel">
              <i class="fa fa-plus me-1"></i>{{ '::SubmitPeriodEvaluation' | abpLocalization }}
            </button>
          </div>
          @if (showSubmitPanel) {
            <div class="card-body">
              <div class="row g-3 align-items-end">
                <div class="col-md-3">
                  <label class="form-label">{{ '::StartDate' | abpLocalization }} *</label>
                  <input type="date" class="form-control form-control-sm" [(ngModel)]="periodStartDate" />
                </div>
                <div class="col-md-3">
                  <label class="form-label">{{ '::EndDate' | abpLocalization }} *</label>
                  <input type="date" class="form-control form-control-sm" [(ngModel)]="periodEndDate" />
                </div>
                <div class="col-md-2">
                  <label class="form-label">{{ '::Score' | abpLocalization }} *</label>
                  <input type="number" min="0" max="100" class="form-control form-control-sm" [(ngModel)]="periodScore" />
                </div>
                <div class="col-md-4 d-flex gap-2">
                  <button type="button" class="btn btn-success btn-sm" [disabled]="isSubmittingPeriod || !periodStartDate || !periodEndDate || periodScore === null" (click)="submitPeriod()">
                    <i class="fa fa-check me-1"></i>{{ '::Submit' | abpLocalization }}
                  </button>
                  <button type="button" class="btn btn-secondary btn-sm" (click)="showSubmitPanel = false">{{ '::Cancel' | abpLocalization }}</button>
                </div>
              </div>
            </div>
          }
        </div>

        <div class="card mb-4">
          <div class="card-header"><h6 class="mb-0">{{ '::PeriodHistory' | abpLocalization }}</h6></div>
          <div class="card-body p-0">
            <table class="table table-sm table-hover mb-0">
              <thead><tr>
                <th>{{ '::StartDate' | abpLocalization }}</th>
                <th>{{ '::EndDate' | abpLocalization }}</th>
                <th class="text-end">{{ '::Score' | abpLocalization }}</th>
              </tr></thead>
              <tbody>
                @for (p of periods; track p.id) {
                  <tr>
                    <td>{{ p.startDate | date:'dd/MM/yyyy' }}</td>
                    <td>{{ p.endDate | date:'dd/MM/yyyy' }}</td>
                    <td class="text-end"><span class="badge bg-info">{{ p.totalScore | number:'1.1-1' }}/100</span></td>
                  </tr>
                } @empty {
                  <tr><td colspan="3" class="text-center text-muted py-3">{{ '::NoPeriodsYet' | abpLocalization }}</td></tr>
                }
              </tbody>
            </table>
          </div>
        </div>

        @if (scorecard.id) {
          <app-document-connections [documentType]="'SupplierScorecard'" [documentId]="scorecard.id" />
          <app-activity-log documentType="SupplierScorecard" [documentId]="scorecard.id" />
        }
      }
    </abp-page>
  `
})
export class SupplierScorecardDetailComponent implements OnInit {
  private service = inject(SupplierScorecardService);
  private route = inject(ActivatedRoute);
  private toaster = inject(ToasterService);
  private l = inject(LocalizationService);
  scorecard: ScorecardDto | null = null;
  periods: ScorecardPeriodDto[] = [];
  isLoading = false;

  showSubmitPanel = false;
  isSubmittingPeriod = false;
  periodStartDate = '';
  periodEndDate = '';
  periodScore: number | null = null;
  showScoreOverride = false;
  isUpdatingScore = false;
  overrideScore: number | null = null;

  ngOnInit() {
    this.load();
  }

  load() {
    const id = this.route.snapshot.paramMap.get('id');
    if (id) {
      this.isLoading = true;
      this.service.get(id).subscribe({
        next: s => { this.scorecard = s; this.isLoading = false; },
        error: (err: any) => { this.isLoading = false; this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')); }
      });
      this.service.getPeriods?.(id).subscribe({
        next: list => { this.periods = list ?? []; },
        error: () => { /* optional period history */ },
      });
    }
  }

  submitPeriod() {
    const id = this.route.snapshot.paramMap.get('id');
    if (!id || !this.periodStartDate || !this.periodEndDate || this.periodScore === null) return;

    this.isSubmittingPeriod = true;
    this.service.submitPeriod(id, {
      startDate: this.periodStartDate,
      endDate: this.periodEndDate,
      score: this.periodScore,
    }).subscribe({
      next: () => {
        this.isSubmittingPeriod = false;
        this.showSubmitPanel = false;
        this.periodStartDate = '';
        this.periodEndDate = '';
        this.periodScore = null;
        this.toaster.success('::PeriodSubmitted');
        this.load();
      },
      error: (err: any) => {
        this.isSubmittingPeriod = false;
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      },
    });
  }

  openScoreOverride(): void {
    this.overrideScore = this.scorecard?.score ?? 0;
    this.showScoreOverride = true;
  }

  saveScoreOverride(): void {
    const id = this.scorecard?.id ?? this.route.snapshot.paramMap.get('id');
    if (!id || this.overrideScore === null || this.isUpdatingScore) return;
    this.isUpdatingScore = true;
    this.service.updateScore(id, this.overrideScore).subscribe({
      next: updated => {
        this.scorecard = updated;
        this.isUpdatingScore = false;
        this.showScoreOverride = false;
        this.toaster.success(this.l.instant('::SuccessfullyUpdated'));
      },
      error: (err: any) => {
        this.isUpdatingScore = false;
        this.toaster.error(extractAbpErrorMessage(err, this.l.instant('::OperationFailed')));
      },
    });
  }

  get activeStanding(): ScorecardStandingDto | undefined {
    return (this.scorecard?.standings ?? []).find(s => this.isCurrentStanding(s));
  }

  get preventPurchaseOrders(): boolean {
    return !!this.activeStanding?.preventPos;
  }

  get preventRfqs(): boolean {
    return !!this.activeStanding?.preventRfqs;
  }

  isCurrentStanding(standing: ScorecardStandingDto): boolean {
    const score = this.scorecard?.score;
    if (score === undefined || standing.minScore === undefined || standing.maxScore === undefined) return false;
    const highestMax = Math.max(...(this.scorecard?.standings ?? []).map(s => s.maxScore ?? 0), 0);
    const isTopBand = standing.maxScore === highestMax;
    return score >= standing.minScore && (isTopBand ? score <= standing.maxScore : score < standing.maxScore);
  }
}
