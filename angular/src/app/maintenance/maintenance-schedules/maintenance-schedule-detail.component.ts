import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { switchMap } from 'rxjs';
import { LocalizationPipe } from '@abp/ng.core';
import type { MaintenanceScheduleDetailDto, MaintenanceScheduleDto } from '../../proxy/maintenance/models';
import { MaintenanceScheduleService } from '../../proxy/maintenance/maintenance-schedule.service';
import { MaintenanceVisitService } from '../../proxy/maintenance/maintenance-visit.service';
import { StatusBadgeComponent } from '../../shared/components/status-badge/status-badge.component';
import { ActivityLogComponent } from '../../shared/components/activity-log/activity-log.component';
import { DocumentConnectionsComponent } from '../../shared/components/document-connections/document-connections.component';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';
import { periodicityLabel } from './maintenance-schedule.util';

@Component({
  selector: 'app-maintenance-schedule-detail',
  standalone: true,
  imports: [CommonModule, RouterModule, LocalizationPipe, StatusBadgeComponent, ActivityLogComponent, DocumentConnectionsComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  templateUrl: './maintenance-schedule-detail.component.html',
})
export class MaintenanceScheduleDetailComponent implements OnInit {
  private route = inject(ActivatedRoute);
  private router = inject(Router);
  private service = inject(MaintenanceScheduleService);
  private visitService = inject(MaintenanceVisitService);
  private toaster = inject(ToasterService);
  private confirmation = inject(ConfirmationService);

  schedule = signal<MaintenanceScheduleDto | null>(null);
  loading = signal(true);
  actionLoading = signal(false);
  readonly periodicityLabel = periodicityLabel;

  get id(): string {
    return this.route.snapshot.paramMap.get('id') ?? '';
  }

  ngOnInit() {
    this.load();
  }

  load() {
    this.loading.set(true);
    this.service.get(this.id).subscribe({
      next: (res) => {
        this.schedule.set(res);
        this.loading.set(false);
      },
      error: (err: any) => {
        this.loading.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      }
    });
  }

  submit() {
    this.actionLoading.set(true);
    this.service.submit(this.id).subscribe({
      next: (res) => {
        if (res?.serialNoOwnershipWarning) {
          this.toaster.warn(res.serialNoOwnershipWarning);
        }
        this.toaster.success('::SuccessfullySubmitted');
        this.actionLoading.set(false);
        this.load();
      },
      error: (err: any) => { this.actionLoading.set(false); this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')); }
    });
  }

  cancel() {
    this.confirmation.warn('::CancelScheduleConfirmation', '::AreYouSure').subscribe((res) => {
      if (res !== Confirmation.Status.confirm) return;
      this.actionLoading.set(true);
      this.service.cancel(this.id).subscribe({
        next: () => {
          this.actionLoading.set(false);
          this.toaster.success('::SuccessfullyCancelled');
          this.load();
        },
        error: (err: any) => { this.actionLoading.set(false); this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')); }
      });
    });
  }

  deleteSchedule() {
    this.confirmation.warn('::DeleteConfirmation', '::AreYouSure').subscribe((res) => {
      if (res !== Confirmation.Status.confirm) return;
      this.actionLoading.set(true);
      this.service.delete(this.id).subscribe({
        next: () => {
          this.actionLoading.set(false);
          this.toaster.success('::SuccessfullyDeleted');
          this.router.navigate(['/maintenance/schedules']);
        },
        error: (err: any) => { this.actionLoading.set(false); this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')); }
      });
    });
  }

  generateSchedule() {
    this.confirmation.warn('::RegenerateScheduleWarning', '::AreYouSure').subscribe((res) => {
      if (res !== Confirmation.Status.confirm) return;
      this.actionLoading.set(true);
      this.service.generateSchedule(this.id).subscribe({
        next: () => {
          this.actionLoading.set(false);
          this.toaster.success('::ScheduleGenerated');
          this.load();
        },
        error: (err: any) => { this.actionLoading.set(false); this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')); }
      });
    });
  }

  makeVisit(detailId?: string) {
    this.actionLoading.set(true);
    this.service.makeMaintenanceVisit(this.id, { scheduleDetailId: detailId || undefined }).pipe(
      switchMap(visitDto => this.visitService.create(visitDto))
    ).subscribe({
      next: created => {
        this.actionLoading.set(false);
        this.toaster.success('::SuccessfullyCreated');
        this.router.navigate(['/maintenance/visits', created.id]);
      },
      error: (err: any) => {
        this.actionLoading.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      },
    });
  }

  isCompleted(d: MaintenanceScheduleDetailDto): boolean {
    return d.completionStatus === 'Fully Completed';
  }

  isPartiallyCompleted(d: MaintenanceScheduleDetailDto): boolean {
    return d.completionStatus === 'Partially Completed';
  }

  getStatusLabel(status: number): string {
    switch (status) {
      case 0: return 'Draft';
      case 1: return 'Submitted';
      case 2: return 'Cancelled';
      default: return 'Draft';
    }
  }

  getCompletedCount(): number {
    return this.schedule()?.completedVisits ?? 0;
  }

  getTotalVisits(): number {
    return this.schedule()?.totalVisits ?? 0;
  }

  getProgressPercent(): number {
    const total = this.getTotalVisits();
    if (total === 0) return 0;
    return Math.round((this.getCompletedCount() / total) * 100);
  }
}
