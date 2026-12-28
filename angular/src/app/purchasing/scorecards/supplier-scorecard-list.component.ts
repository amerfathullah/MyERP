import { Component, inject, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { PaginationComponent, type PageEvent } from '../../shared/components/pagination/pagination.component';
import { SupplierScorecardService } from '../../proxy/purchasing/supplier-scorecard.service';
import type { ScorecardDto, ScorecardStandingDto } from '../../proxy/purchasing/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-supplier-scorecard-list',
  standalone: true,
  imports: [PaginationComponent, CommonModule, RouterModule, PageModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::SupplierScorecards' | abpLocalization">
      <div class="d-flex justify-content-end gap-2 mb-3">
        <button class="btn btn-primary btn-sm" routerLink="/purchasing/scorecards/new">
          <i class="fa fa-plus me-1"></i>{{ '::NewScorecard' | abpLocalization }}
        </button>
      </div>
      @if (isLoading) {
        <div class="text-center py-5"><i class="fa fa-spinner fa-spin fa-2x"></i></div>
      }
      @if (!isLoading && scorecards.length === 0) {
        <div class="text-center py-5">
          <i class="fa fa-star-half-stroke fa-3x text-muted mb-3 d-block"></i>
          <p class="text-muted">{{ '::NoScorecardsYet' | abpLocalization }}</p>
        </div>
      } @else if (!isLoading) {
        <div class="card"><div class="card-body">
          <table class="table table-hover mb-0">
            <thead><tr>
              <th>{{ '::Supplier' | abpLocalization }}</th>
              <th>{{ '::Score' | abpLocalization }}</th>
              <th>{{ '::Standing' | abpLocalization }}</th>
              <th>{{ '::Period' | abpLocalization }}</th>
              <th>{{ '::Enforcement' | abpLocalization }}</th>
              <th class="text-end">{{ '::Actions' | abpLocalization }}</th>
            </tr></thead>
            <tbody>
              @for (s of scorecards; track s.id) {
                <tr>
                  <td><a [routerLink]="['/purchasing/scorecards', s.id]" class="fw-semibold">{{ s.supplierName || s.supplierId }}</a></td>
                  <td>
                    <span class="badge" [class]="getScoreBadge(s.score ?? 0)">{{ s.score | number:'1.0-0' }}/100</span>
                  </td>
                  <td>{{ s.currentStanding ?? '—' }}</td>
                  <td>{{ s.periodType }}</td>
                  <td>
                    @if (hasEnforcement(s)) {
                      @if (isPoBlocked(s)) { <span class="badge bg-danger me-1"><i class="fa fa-ban me-1"></i>PO</span> }
                      @if (isRfqBlocked(s)) { <span class="badge bg-danger me-1"><i class="fa fa-ban me-1"></i>RFQ</span> }
                      @if (isPoWarned(s)) { <span class="badge bg-warning text-dark me-1">{{ '::WarnPO' | abpLocalization }}</span> }
                      @if (isRfqWarned(s)) { <span class="badge bg-warning text-dark me-1">{{ '::WarnRFQ' | abpLocalization }}</span> }
                    } @else {
                      <span class="badge bg-light text-dark">None</span>
                    }
                  </td>
                  <td class="text-end">
                    <div class="btn-group btn-group-sm">
                      <a [routerLink]="['/purchasing/scorecards', s.id]" class="btn btn-outline-secondary">
                        <i class="fa fa-eye"></i>
                      </a>
                      <button type="button" class="btn btn-outline-danger" (click)="delete(s)">
                        <i class="fa fa-trash"></i>
                      </button>
                    </div>
                  </td>
                </tr>
              }
            </tbody>
          </table>
        </div></div>
        <app-pagination [totalCount]="totalCount" [pageSize]="pageSize" [currentPage]="currentPage"
          (pageChange)="onPageChange($event)" />
      }
    </abp-page>
  `
})
export class SupplierScorecardListComponent implements OnInit {
  private service = inject(SupplierScorecardService);
  private confirmation = inject(ConfirmationService, { optional: true });
  private toaster = inject(ToasterService);

  scorecards: ScorecardDto[] = [];
  isLoading = false;
  totalCount = 0;
  pageSize = 20;
  currentPage = 0;

  ngOnInit() { this.loadData(); }

  loadData() {
    this.isLoading = true;
    this.service.getList({ sorting: '', skipCount: this.currentPage * this.pageSize, maxResultCount: this.pageSize }).subscribe({
      next: res => { this.scorecards = res.items ?? []; this.totalCount = res.totalCount ?? 0; this.isLoading = false; },
      error: (err: any) => { this.isLoading = false; this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')); }
    });
  }

  delete(s: ScorecardDto) {
    const run = () => {
      this.service.delete(s.id!).subscribe({
        next: () => { this.toaster.success('::SuccessfullyDeleted'); this.loadData(); },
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

  getScoreBadge(score: number): string {
    if (score >= 70) return 'bg-success';
    if (score >= 40) return 'bg-warning';
    return 'bg-danger';
  }

  activeStanding(s: ScorecardDto): ScorecardStandingDto | undefined {
    const score = s.score;
    const standings = s.standings ?? [];
    if (score === undefined || standings.length === 0) return undefined;
    const highestMax = Math.max(...standings.map(st => st.maxScore ?? 0), 0);
    return standings.find(st => {
      const min = st.minScore ?? 0;
      const max = st.maxScore ?? 0;
      return score >= min && (max === highestMax ? score <= max : score < max);
    });
  }

  hasEnforcement(s: ScorecardDto): boolean {
    const st = this.activeStanding(s);
    return !!(st && (st.preventPos || st.preventRfqs || st.warnPos || st.warnRfqs));
  }

  isPoBlocked(s: ScorecardDto): boolean {
    return !!this.activeStanding(s)?.preventPos;
  }

  isRfqBlocked(s: ScorecardDto): boolean {
    return !!this.activeStanding(s)?.preventRfqs;
  }

  isPoWarned(s: ScorecardDto): boolean {
    return !!this.activeStanding(s)?.warnPos;
  }

  isRfqWarned(s: ScorecardDto): boolean {
    return !!this.activeStanding(s)?.warnRfqs;
  }

  onPageChange(e: PageEvent) { this.currentPage = e.pageIndex; this.loadData(); }
}
