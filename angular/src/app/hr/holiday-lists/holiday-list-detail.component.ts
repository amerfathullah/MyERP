import { Component, inject, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ActivatedRoute, RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { HolidayListDetailService } from '../../shared/services/detail-services';
import type { HolidayListDto } from '../../proxy/human-resources/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

import { BreadcrumbComponent } from '../../shared/components/breadcrumb/breadcrumb.component';
import { ActivityLogComponent } from '../../shared/components/activity-log/activity-log.component';
import { DocumentConnectionsComponent } from '../../shared/components/document-connections/document-connections.component';

@Component({
  selector: 'app-holiday-list-detail',
  standalone: true,
  imports: [BreadcrumbComponent, ActivityLogComponent, DocumentConnectionsComponent, CommonModule, RouterModule, PageModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::HolidayLists' | abpLocalization">
  <app-breadcrumb />
      @if (data) {
        <div class="card mb-3"><div class="card-body">
          <h5>{{ data.name }} ({{ data.year }})</h5>
          <p><strong>{{ '::WeeklyOff' | abpLocalization }}:</strong> {{ data.weeklyOff ?? '—' }}</p>
        </div></div>
        <div class="card"><div class="card-body">
          <table class="table table-sm">
            <thead><tr><th>{{ '::Date' | abpLocalization }}</th><th>{{ '::Description' | abpLocalization }}</th><th>{{ '::WeeklyOff' | abpLocalization }}</th></tr></thead>
            <tbody>
              @for (h of data.holidays ?? []; track h.id) {
                <tr><td>{{ h.holidayDate | date:'dd/MM/yyyy' }}</td><td>{{ h.description }}</td><td>{{ h.isWeeklyOff ? '✓' : '' }}</td></tr>
              }
            </tbody>
          </table>
        </div></div>
        <app-document-connections documentType="HolidayList" [documentId]="data.id!" />
        <app-activity-log documentType="HolidayList" [documentId]="data.id!" />
      }
    </abp-page>
  `,
})
export class HolidayListDetailComponent implements OnInit {
  private route = inject(ActivatedRoute);
  private service = inject(HolidayListDetailService);
  private toaster = inject(ToasterService);
  data: HolidayListDto | null = null;
  ngOnInit() {
    const id = this.route.snapshot.paramMap.get('id')!;
    this.service.get(id).subscribe({
      next: (r) => this.data = r,
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }
}
