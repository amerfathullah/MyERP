import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { Router, RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { BranchService } from '../../proxy/core/branch.service';
import { StatusBadgeComponent } from '../../shared/components/status-badge/status-badge.component';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { WarehouseService } from '../../proxy/inventory/warehouse.service';
import type { WarehouseDto } from '../../proxy/inventory/models';
import { PaginationComponent, type PageEvent } from '../../shared/components/pagination/pagination.component';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-warehouse-list',
  standalone: true,
  imports: [CommonModule, RouterModule, PageModule, LocalizationPipe, StatusBadgeComponent, PaginationComponent],
  templateUrl: './warehouse-list.component.html',
  changeDetection: ChangeDetectionStrategy.Eager,
  styleUrls: ['./warehouse-list.component.scss'],
})
export class WarehouseListComponent implements OnInit {
  private warehouseService = inject(WarehouseService);
  private router = inject(Router);
  private branchService = inject(BranchService);
  private companyContext = inject(CompanyContextService);
  private toaster = inject(ToasterService);

  warehouses: WarehouseDto[] = [];
  totalCount = 0;
  isLoading = false;
  pageSize = 10;
  currentPage = 0;
  branchNames = signal<Record<string, string>>({});

  ngOnInit(): void {
    this.loadWarehouses(this.currentPage * this.pageSize, this.pageSize);
    this.branchService.getList({ skipCount: 0, maxResultCount: 200, sorting: '' }).subscribe({
      next: (res) => {
        const map: Record<string, string> = {};
        (res.items ?? []).forEach((b: any) => { map[b.id] = b.name ?? b.branchCode ?? '—'; });
        this.branchNames.set(map);
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  loadWarehouses(skipCount: number, maxResultCount: number): void {
    this.isLoading = true;
    const companyId = this.companyContext.currentCompanyId() || undefined;
    this.warehouseService.getList({ companyId, skipCount, maxResultCount, sorting: '' } as any).subscribe({
      next: (res) => {
        this.warehouses = res.items ?? [];
        this.totalCount = res.totalCount ?? 0;
        this.isLoading = false;
      },
      error: (err: any) => {
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
        this.isLoading = false;
      },
    });
  }

  onPageChange(event: PageEvent): void {
    this.currentPage = event.pageIndex;
    this.loadWarehouses(event.pageIndex * this.pageSize, this.pageSize);
  }

  createWarehouse(): void {
    this.router.navigate(['/inventory/warehouses/new']);
  }
}
