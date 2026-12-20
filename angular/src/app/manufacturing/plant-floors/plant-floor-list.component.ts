import { Component, OnInit, inject, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { RouterModule } from '@angular/router';
import { FormsModule } from '@angular/forms';
import { ConfirmationService, Confirmation, ToasterService } from '@abp/ng.theme.shared';
import { LocalizationPipe } from '@abp/ng.core';
import { PlantFloorService } from '../../proxy/manufacturing/plant-floor.service';
import { PlantFloorDto } from '../../proxy/manufacturing/models';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-plant-floor-list',
  standalone: true,
  imports: [CommonModule, RouterModule, FormsModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <div class="card">
      <div class="card-header d-flex justify-content-between align-items-center">
        <h5 class="card-title mb-0">{{ '::PlantFloors' | abpLocalization }}</h5>
        <a routerLink="/manufacturing/plant-floors/new" class="btn btn-primary btn-sm">{{ '::NewPlantFloor' | abpLocalization }}</a>
      </div>
      <div class="card-body">
        <div class="row mb-3">
          <div class="col-md-4">
            <input type="text" class="form-control form-control-sm" [placeholder]="'::Placeholder:FilterByName' | abpLocalization" [(ngModel)]="filter" (ngModelChange)="load()">
          </div>
        </div>

        <table class="table table-bordered table-hover">
          <thead class="table-light">
            <tr>
              <th>{{ '::FloorName' | abpLocalization }}</th>
              <th>{{ '::Company' | abpLocalization }}</th>
              <th>{{ '::StagingWarehouse' | abpLocalization }}</th>
              <th>{{ '::Description' | abpLocalization }}</th>
              <th class="text-center">{{ '::Status' | abpLocalization }}</th>
              <th class="text-end">{{ '::Actions' | abpLocalization }}</th>
            </tr>
          </thead>
          <tbody>
            @for (item of items; track item.id) {
              <tr>
                <td>
                  <a [routerLink]="['/manufacturing/plant-floors', item.id, 'edit']" class="fw-semibold">
                    {{ item.floorName }}
                  </a>
                </td>
                <td>{{ item.companyName || '—' }}</td>
                <td>{{ item.warehouseName || '—' }}</td>
                <td>{{ item.description || '—' }}</td>
                <td class="text-center">
                  <span class="badge" [ngClass]="item.isActive ? 'bg-success' : 'bg-secondary'">
                    {{ (item.isActive ? '::Active' : '::Inactive') | abpLocalization }}
                  </span>
                </td>
                <td class="text-end">
                  <a [routerLink]="['/manufacturing/plant-floors', item.id, 'edit']" class="btn btn-sm btn-outline-primary me-2">{{ '::Edit' | abpLocalization }}</a>
                  <button class="btn btn-sm btn-outline-danger" (click)="delete(item)">{{ '::Delete' | abpLocalization }}</button>
                </td>
              </tr>
            } @empty {
              <tr>
                <td colspan="6" class="text-center text-muted py-4">{{ '::NoPlantFloorsFound' | abpLocalization }}</td>
              </tr>
            }
          </tbody>
        </table>
      </div>
    </div>
  `
})
export class PlantFloorListComponent implements OnInit {
  private service = inject(PlantFloorService);
  private confirmation = inject(ConfirmationService);
  private toaster = inject(ToasterService);
  private companyContext = inject(CompanyContextService);

  items: PlantFloorDto[] = [];
  filter = '';

  ngOnInit() {
    this.load();
  }

  load(): void {
    const companyId = this.companyContext.currentCompanyId() || undefined;
    this.service.getList({ companyId, filter: this.filter, maxResultCount: 200, skipCount: 0 } as any).subscribe(res => {
      this.items = res.items ?? [];
    });
  }

  delete(item: PlantFloorDto): void {
    this.confirmation.warn('::AreYouSure', '::AreYouSure').subscribe(status => {
      if (status !== Confirmation.Status.confirm) return;
      this.service.delete(item.id!).subscribe({
        next: () => {
          this.toaster.success('::SuccessfullyDeleted');
          this.load();
        },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
    });
  }
}
