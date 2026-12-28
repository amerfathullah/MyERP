import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { LocalizationPipe } from '@abp/ng.core';
import { CostCenterService } from '../../proxy/accounting/cost-center.service';
import { CostCenterAllocationService } from '../../proxy/accounting/cost-center-allocation.service';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { todayLocalDate } from '../../shared/utils/date-defaults.util';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

interface AllocationEntry {
  id?: string;
  childCostCenterId: string;
  percentage: number;
}

interface Allocation {
  id: string;
  companyId?: string;
  mainCostCenterId: string;
  validFrom?: string;
  isActive?: boolean;
  entries: AllocationEntry[];
}

interface CostCenter {
  id?: string;
  name?: string;
  isGroup?: boolean;
  isActive?: boolean;
}

@Component({
  selector: 'app-cost-center-allocation-list',
  standalone: true,
  imports: [CommonModule, FormsModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <div class="container-fluid">
      <div class="row mb-3">
        <div class="col">
          <h4>{{ '::CostCenterAllocations' | abpLocalization }}</h4>
        </div>
        <div class="col-auto">
          <button class="btn btn-primary btn-sm" (click)="showCreateForm = !showCreateForm">
            <i class="fa fa-plus me-1"></i>{{ '::NewAllocation' | abpLocalization }}
          </button>
        </div>
      </div>

      @if (showCreateForm) {
        <div class="card mb-4">
          <div class="card-body">
            <h6>{{ '::CreateAllocation' | abpLocalization }}</h6>
            <div class="row g-3 mb-3">
              <div class="col-md-4">
                <label class="form-label">{{ '::MainCostCenter' | abpLocalization }}</label>
                <select class="form-select form-select-sm" [(ngModel)]="newAllocation.mainCostCenterId">
                  <option value="">-- {{ '::Select' | abpLocalization }} --</option>
                  @for (cc of costCenters(); track cc.id) {
                    @if (!cc.isGroup && cc.isActive !== false) {
                      <option [value]="cc.id">{{ cc.name }}</option>
                    }
                  }
                </select>
              </div>
              <div class="col-md-3">
                <label class="form-label">{{ '::ValidFrom' | abpLocalization }}</label>
                <input type="date" class="form-control form-control-sm" [(ngModel)]="newAllocation.validFrom">
              </div>
            </div>

            <h6 class="mt-3">{{ '::AllocationEntries' | abpLocalization }}</h6>
            <table class="table table-sm table-bordered">
              <thead>
                <tr>
                  <th>{{ '::ChildCostCenter' | abpLocalization }}</th>
                  <th style="width: 120px">{{ '::Percentage' | abpLocalization }}</th>
                  <th style="width: 60px"></th>
                </tr>
              </thead>
              <tbody>
                @for (entry of newAllocation.entries; track $index) {
                  <tr>
                    <td>
                      <select class="form-select form-select-sm" [(ngModel)]="entry.childCostCenterId">
                        <option value="">-- {{ '::Select' | abpLocalization }} --</option>
                        @for (cc of costCenters(); track cc.id) {
                          @if (!cc.isGroup && cc.isActive !== false && cc.id !== newAllocation.mainCostCenterId) {
                            <option [value]="cc.id">{{ cc.name }}</option>
                          }
                        }
                      </select>
                    </td>
                    <td><input type="number" class="form-control form-control-sm" [(ngModel)]="entry.percentage" min="0.01" max="100" step="0.01"></td>
                    <td><button class="btn btn-sm btn-outline-danger" (click)="removeEntry($index)"><i class="fa fa-times"></i></button></td>
                  </tr>
                }
              </tbody>
            </table>
            <div class="d-flex justify-content-between align-items-center">
              <button class="btn btn-sm btn-outline-secondary" (click)="addEntry()">
                <i class="fa fa-plus me-1"></i>{{ '::AddEntry' | abpLocalization }}
              </button>
              <span class="badge" [class.bg-success]="totalPercentage === 100" [class.bg-danger]="totalPercentage !== 100">
                {{ '::Total' | abpLocalization }}: {{ totalPercentage }}%
              </span>
            </div>
            <div class="mt-3">
              <button class="btn btn-primary btn-sm" (click)="createAllocation()" [disabled]="totalPercentage !== 100 || !newAllocation.mainCostCenterId">
                {{ '::Save' | abpLocalization }}
              </button>
              <button class="btn btn-outline-secondary btn-sm ms-2" (click)="showCreateForm = false">
                {{ '::Cancel' | abpLocalization }}
              </button>
            </div>
          </div>
        </div>
      }

      @if (allocations().length === 0) {
        <div class="text-center text-muted py-5">
          <i class="fa fa-sitemap fa-3x mb-3"></i>
          <p>{{ '::NoCostCenterAllocationsYet' | abpLocalization }}</p>
        </div>
      } @else {
        <div class="table-responsive">
          <table class="table table-hover table-sm">
            <thead>
              <tr>
                <th>{{ '::MainCostCenter' | abpLocalization }}</th>
                <th>{{ '::ValidFrom' | abpLocalization }}</th>
                <th>{{ '::Entries' | abpLocalization }}</th>
                <th>{{ '::Status' | abpLocalization }}</th>
                <th></th>
              </tr>
            </thead>
            <tbody>
              @for (alloc of allocations(); track alloc.id) {
                <tr>
                  <td>{{ getCostCenterName(alloc.mainCostCenterId) }}</td>
                  <td>{{ alloc.validFrom | date:'dd/MM/yyyy' }}</td>
                  <td>{{ alloc.entries.length }} {{ '::Entries' | abpLocalization }}</td>
                  <td>
                    <span class="badge" [class.bg-success]="alloc.isActive" [class.bg-secondary]="!alloc.isActive">
                      {{ alloc.isActive ? 'Active' : 'Inactive' }}
                    </span>
                  </td>
                  <td>
                    <button class="btn btn-sm btn-outline-warning" (click)="toggleActive(alloc.id)">
                      <i class="fa" [class.fa-pause]="alloc.isActive" [class.fa-play]="!alloc.isActive"></i>
                    </button>
                    <button class="btn btn-sm btn-outline-danger ms-1" (click)="deleteAllocation(alloc.id)">
                      <i class="fa fa-trash"></i>
                    </button>
                  </td>
                </tr>
              }
            </tbody>
          </table>
        </div>
      }
    </div>
  `
})
export class CostCenterAllocationListComponent implements OnInit {
  private costCenterService = inject(CostCenterService);
  private costCenterAllocationService = inject(CostCenterAllocationService);
  private toaster = inject(ToasterService);
  private confirmation = inject(ConfirmationService);
  private companyContext = inject(CompanyContextService);

  allocations = signal<Allocation[]>([]);
  costCenters = signal<CostCenter[]>([]);
  showCreateForm = false;

  newAllocation = {
    mainCostCenterId: '',
    validFrom: todayLocalDate(),
    entries: [{ childCostCenterId: '', percentage: 0 }] as AllocationEntry[]
  };

  get totalPercentage(): number {
    const sum = this.newAllocation.entries.reduce((acc, e) => acc + (Number(e.percentage) || 0), 0);
    return Math.round(sum * 10000) / 10000;
  }

  ngOnInit() {
    this.loadCostCenters();
    this.loadAllocations();
  }

  loadCostCenters() {
    const companyId = this.companyContext.currentCompanyId();
    this.costCenterService.getList({ companyId, maxResultCount: 500, skipCount: 0, sorting: '' } as any).subscribe({
      next: res => {
        this.costCenters.set(
          ((res.items ?? []) as any[]).filter(
            cc => !cc.isGroup && (!companyId || !cc.companyId || cc.companyId === companyId)
          ) as CostCenter[]
        );
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  loadAllocations() {
    const companyId = this.companyContext.currentCompanyId();
    this.costCenterAllocationService.getList({ companyId, maxResultCount: 100, skipCount: 0, sorting: '' } as any).subscribe({
      next: res => this.allocations.set((res.items ?? []) as Allocation[]),
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  addEntry() {
    this.newAllocation.entries.push({ childCostCenterId: '', percentage: 0 });
  }

  removeEntry(index: number) {
    this.newAllocation.entries.splice(index, 1);
  }

  createAllocation() {
    const companyId = this.companyContext.currentCompanyId();
    const dto = {
      companyId,
      mainCostCenterId: this.newAllocation.mainCostCenterId,
      validFrom: this.newAllocation.validFrom,
      entries: this.newAllocation.entries.filter(e => e.childCostCenterId)
    };
    this.costCenterAllocationService.create(dto as any).subscribe({
      next: () => {
        this.toaster.success('::SuccessfullyCreated');
        this.showCreateForm = false;
        this.newAllocation = { mainCostCenterId: '', validFrom: todayLocalDate(), entries: [{ childCostCenterId: '', percentage: 0 }] };
        this.loadAllocations();
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'))
    });
  }

  toggleActive(id: string) {
    this.costCenterAllocationService.toggleActive(id).subscribe({
      next: () => this.loadAllocations(),
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'))
    });
  }

  deleteAllocation(id: string) {
    this.confirmation.warn('::DeleteConfirmation', '::AreYouSure').subscribe(status => {
      if (status !== Confirmation.Status.confirm) return;
      this.costCenterAllocationService.delete(id).subscribe({
        next: () => this.loadAllocations(),
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'))
      });
    });
  }

  getCostCenterName(id: string): string {
    return this.costCenters().find(cc => cc.id === id)?.name || '—';
  }
}
