import { Component, inject, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { AssetMaintenanceTeamService } from '../../proxy/assets/asset-maintenance-team.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { PageEvent, PaginationComponent } from '../../shared/components/pagination/pagination.component';
import type { AssetMaintenanceTeamDto } from '../../proxy/assets/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-asset-maintenance-team-list',
  standalone: true,
  imports: [CommonModule, RouterModule, PageModule, LocalizationPipe, PaginationComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::AssetMaintenanceTeams' | abpLocalization">
      <div class="d-flex justify-content-end gap-2 mb-3">
        <button class="btn btn-primary btn-sm" routerLink="/assets/maintenance-teams/new">
          <i class="fa fa-plus me-1"></i>{{ '::NewAssetMaintenanceTeam' | abpLocalization }}
        </button>
      </div>

      @if (teams.length === 0) {
        <div class="text-center py-5">
          <i class="fa fa-people-group fa-3x text-muted mb-3 d-block"></i>
          <p class="text-muted">{{ '::NoAssetMaintenanceTeamsYet' | abpLocalization }}</p>
        </div>
      } @else {
        <div class="card">
          <div class="card-body">
            <table class="table table-hover mb-0">
              <thead>
                <tr>
                  <th>{{ '::TeamName' | abpLocalization }}</th>
                  <th class="text-end">{{ '::Members' | abpLocalization }}</th>
                  <th></th>
                </tr>
              </thead>
              <tbody>
                @for (t of teams; track t.id) {
                  <tr>
                    <td>{{ t.teamName }}</td>
                    <td class="text-end">{{ t.members?.length ?? 0 }}</td>
                    <td>
                      <div class="btn-group btn-group-sm">
                        <a class="btn btn-outline-primary" [routerLink]="['/assets/maintenance-teams', t.id]">
                          <i class="fa fa-pencil"></i>
                        </a>
                        <button class="btn btn-outline-danger" (click)="remove(t)"><i class="fa fa-trash"></i></button>
                      </div>
                    </td>
                  </tr>
                }
              </tbody>
            </table>
            <app-pagination
              [totalCount]="totalCount"
              [pageSize]="pageSize"
              [currentPage]="currentPage"
              (pageChange)="onPageChange($event)">
            </app-pagination>
          </div>
        </div>
      }
    </abp-page>
  `,
})
export class AssetMaintenanceTeamListComponent implements OnInit {
  private service = inject(AssetMaintenanceTeamService);
  private confirmation = inject(ConfirmationService);
  private toaster = inject(ToasterService);
  private companyContext = inject(CompanyContextService);

  teams: AssetMaintenanceTeamDto[] = [];
  totalCount = 0;
  pageSize = 20;
  currentPage = 0;

  ngOnInit(): void { this.load(); }

  onPageChange(event: PageEvent): void {
    this.currentPage = event.pageIndex;
    this.pageSize = event.pageSize;
    this.load();
  }

  load(): void {
    const companyId = this.companyContext.currentCompanyId() || undefined;
    this.service.getList({
      companyId,
      skipCount: this.currentPage * this.pageSize,
      maxResultCount: this.pageSize,
    }).subscribe({
      next: r => {
        this.teams = r.items ?? [];
        this.totalCount = r.totalCount ?? 0;
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  remove(t: AssetMaintenanceTeamDto): void {
    this.confirmation.warn('::AreYouSure', '::AreYouSure').subscribe((status) => {
      if (status !== Confirmation.Status.confirm) return;
      this.service.delete(t.id!).subscribe({
        next: () => { this.toaster.success('::SuccessfullyDeleted'); this.load(); },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
    });
  }
}
