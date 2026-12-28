import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { switchMap } from 'rxjs';
import { LocalizationPipe } from '@abp/ng.core';
import { MaintenanceService } from '../../proxy/assets/maintenance.service';
import { MaintenanceScheduleDetailDto, MaintenanceScheduleDto } from '../../proxy/assets/models';
import { MaintenanceScheduleService } from '../../proxy/maintenance/maintenance-schedule.service';
import { MaintenanceVisitService } from '../../proxy/maintenance/maintenance-visit.service';
import { ItemService } from '../../proxy/inventory/item.service';
import { SerialNoService } from '../../proxy/inventory/serial-no.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { SalesPersonService } from '../../proxy/sales/sales-person.service';
import { SalesOrderService } from '../../proxy/sales/sales-order.service';
import { StatusBadgeComponent } from '../../shared/components/status-badge/status-badge.component';
import { ActivityLogComponent } from '../../shared/components/activity-log/activity-log.component';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-maintenance-schedule-detail',
  standalone: true,
  imports: [CommonModule, RouterModule, LocalizationPipe, StatusBadgeComponent, ActivityLogComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  templateUrl: './maintenance-schedule-detail.component.html',
})
export class MaintenanceScheduleDetailComponent implements OnInit {
  private route = inject(ActivatedRoute);
  private router = inject(Router);
  private service = inject(MaintenanceService);
  private scheduleService = inject(MaintenanceScheduleService);
  private visitService = inject(MaintenanceVisitService);
  private itemService = inject(ItemService);
  private customerService = inject(CustomerService);
  private serialNoService = inject(SerialNoService, { optional: true });
  private salesPersonService = inject(SalesPersonService, { optional: true });
  private salesOrderService = inject(SalesOrderService, { optional: true });
  private toaster = inject(ToasterService);
  private confirmation = inject(ConfirmationService);

  schedule = signal<MaintenanceScheduleDto | null>(null);
  loading = signal(true);
  actionLoading = signal(false);
  itemName = signal('—');
  customerName = signal('—');
  serialNumber = signal('—');
  salesPersonName = signal('—');
  salesOrderNumber = signal('—');

  get id(): string {
    return this.route.snapshot.paramMap.get('id') ?? '';
  }

  ngOnInit() {
    this.load();
  }

  load() {
    this.loading.set(true);
    this.service.getSchedule(this.id).subscribe({
      next: (res) => {
        this.schedule.set(res);
        this.loading.set(false);
        this.resolveNames(res);
      },
      error: (err: any) => {
        this.loading.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      }
    });
  }

  private resolveNames(s: MaintenanceScheduleDto) {
    if (s.itemId) {
      this.itemService.get(s.itemId).subscribe({
        next: (item: any) => this.itemName.set(item.itemCode || item.itemName || '—'),
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'))
      });
    }
    if (s.customerId) {
      this.customerService.get(s.customerId).subscribe({
        next: (cust: any) => this.customerName.set(cust.customerName || cust.name || '—'),
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'))
      });
    }
    if (s.serialNoId && this.serialNoService) {
      this.serialNoService.get(s.serialNoId).subscribe({
        next: (sn: any) => this.serialNumber.set(sn.serialNumber || '—'),
      });
    }
    if (s.salesPersonId && this.salesPersonService) {
      this.salesPersonService.get(s.salesPersonId).subscribe({
        next: (sp: any) => this.salesPersonName.set(sp.name || '—'),
      });
    }
    if (s.salesOrderId && this.salesOrderService) {
      this.salesOrderService.get(s.salesOrderId).subscribe({
        next: (so: any) => this.salesOrderNumber.set(so.orderNumber || '—'),
      });
    }
  }

  submit() {
    this.actionLoading.set(true);
    this.service.submitSchedule(this.id).subscribe({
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
      this.service.cancelSchedule(this.id).subscribe({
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
      this.service.deleteSchedule(this.id).subscribe({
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
      this.scheduleService.generateSchedule(this.id).subscribe({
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
    this.scheduleService.makeMaintenanceVisit(this.id, { scheduleDetailId: detailId || undefined }).pipe(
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

  isPartiallyCompleted(d: MaintenanceScheduleDetailDto): boolean {
    return !d.isCompleted && (d.completionStatus === 'Partially Completed');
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
    return this.schedule()?.details?.filter(d => d.isCompleted).length ?? 0;
  }

  getTotalVisits(): number {
    return this.schedule()?.details?.length ?? 0;
  }

  getProgressPercent(): number {
    const total = this.getTotalVisits();
    if (total === 0) return 0;
    return Math.round((this.getCompletedCount() / total) * 100);
  }
}
