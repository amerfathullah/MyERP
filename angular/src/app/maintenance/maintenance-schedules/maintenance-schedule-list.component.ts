import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { RouterModule } from '@angular/router';
import { FormsModule } from '@angular/forms';
import { LocalizationPipe } from '@abp/ng.core';
import { MaintenanceService } from '../../proxy/assets/maintenance.service';
import { MaintenanceScheduleDto } from '../../proxy/assets/models';
import { ItemService } from '../../proxy/inventory/item.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { PaginationComponent, PageEvent } from '../../shared/components/pagination/pagination.component';
import { StatusBadgeComponent } from '../../shared/components/status-badge/status-badge.component';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-maintenance-schedule-list',
  standalone: true,
  imports: [CommonModule, RouterModule, FormsModule, LocalizationPipe, PaginationComponent, StatusBadgeComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  templateUrl: './maintenance-schedule-list.component.html',
})
export class MaintenanceScheduleListComponent implements OnInit {
  private service = inject(MaintenanceService);
  private itemService = inject(ItemService);
  private customerService = inject(CustomerService);
  private companyContext = inject(CompanyContextService);
  private toaster = inject(ToasterService);
  private confirmation = inject(ConfirmationService, { optional: true });

  schedules = signal<MaintenanceScheduleDto[]>([]);
  totalCount = signal(0);
  loading = signal(false);
  itemNames = signal<Record<string, string>>({});
  customerNames = signal<Record<string, string>>({});
  customers = signal<{ id: string; name: string }[]>([]);
  searchTerm = '';
  filterStatus: number | null = null;
  filterCustomerId = '';
  currentPage = 0;
  pageSize = 20;

  ngOnInit() {
    this.loadLookups();
    this.loadData();
  }

  private loadLookups() {
    const companyId = this.companyContext.currentCompanyId() || undefined;
    this.itemService.getList({ companyId, maxResultCount: 500 } as any).subscribe({
      next: (res) => {
        const map: Record<string, string> = {};
        (res.items ?? []).forEach((i: any) => { map[i.id] = i.itemCode || i.itemName || i.id; });
        this.itemNames.set(map);
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'))
    });
    this.customerService.getList({ maxResultCount: 200 } as any).subscribe({
      next: (res) => {
        const map: Record<string, string> = {};
        const list: { id: string; name: string }[] = [];
        (res.items ?? []).forEach((c: any) => {
          const name = c.customerName || c.name || c.id;
          map[c.id] = name;
          list.push({ id: c.id, name });
        });
        this.customerNames.set(map);
        this.customers.set(list);
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'))
    });
  }

  getItemName(id: string | undefined): string {
    if (!id) return '—';
    return this.itemNames()[id] || '—';
  }

  getCustomerName(id: string | undefined): string {
    if (!id) return '—';
    return this.customerNames()[id] || '—';
  }

  loadData() {
    this.loading.set(true);
    const companyId = this.companyContext.currentCompanyId() || undefined;
    this.service.getScheduleList({
      companyId,
      customerId: this.filterCustomerId || undefined,
      status: this.filterStatus ?? undefined,
      filter: this.searchTerm.trim() || undefined,
      skipCount: this.currentPage * this.pageSize,
      maxResultCount: this.pageSize,
      sorting: 'startDate desc',
    }).subscribe({
      next: (res) => {
        this.schedules.set(res.items ?? []);
        this.totalCount.set(res.totalCount ?? 0);
        this.loading.set(false);
      },
      error: (err: any) => {
        this.loading.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      }
    });
  }

  onPageChange(event: PageEvent) {
    this.currentPage = event.pageIndex;
    this.loadData();
  }

  onSearch() {
    this.currentPage = 0;
    this.loadData();
  }

  submitSchedule(id: string) {
    this.service.submitSchedule(id).subscribe({
      next: (res) => {
        if (res?.serialNoOwnershipWarning) {
          this.toaster.warn(res.serialNoOwnershipWarning);
        }
        this.toaster.success('::SuccessfullySubmitted');
        this.loadData();
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'))
    });
  }

  cancelSchedule(id: string) {
    const run = () => {
      this.service.cancelSchedule(id).subscribe({
        next: () => {
          this.toaster.success('::SuccessfullyCancelled');
          this.loadData();
        },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'))
      });
    };
    if (this.confirmation) {
      this.confirmation.warn('::CancelScheduleConfirmation', '::AreYouSure').subscribe((status) => {
        if (status === Confirmation.Status.confirm) run();
      });
    } else {
      run();
    }
  }

  deleteSchedule(id: string) {
    const run = () => {
      this.service.deleteSchedule(id).subscribe({
        next: () => {
          this.toaster.success('::SuccessfullyDeleted');
          this.loadData();
        },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'))
      });
    };
    if (this.confirmation) {
      this.confirmation.warn('::DeleteConfirmation', '::AreYouSure').subscribe((status) => {
        if (status === Confirmation.Status.confirm) run();
      });
    } else {
      run();
    }
  }

  getCompletedVisitsCount(s: MaintenanceScheduleDto): number {
    return (s.details ?? []).filter(d => d.isCompleted).length;
  }

  getStatusLabel(status: number): string {
    switch (status) {
      case 0: return 'Draft';
      case 1: return 'Submitted';
      case 2: return 'Cancelled';
      default: return 'Draft';
    }
  }

  getPeriodicityLabel(periodicity: string | undefined): string {
    if (!periodicity) return '—';
    return periodicity;
  }
}
