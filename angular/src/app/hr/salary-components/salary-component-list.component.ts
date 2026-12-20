import { Component, inject, signal, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { LocalizationPipe } from '@abp/ng.core';
import { Confirmation, ToasterService, ConfirmationService } from '@abp/ng.theme.shared';
import { SalaryComponentService } from '../../proxy/human-resources/salary-component.service';
import type { CreateUpdateSalaryComponentDto, SalaryComponentDto } from '../../proxy/human-resources/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  standalone: true,
  selector: 'app-salary-component-list',
  imports: [CommonModule, FormsModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <div class="container-fluid my-3">
      <div class="card">
        <div class="card-header d-flex justify-content-between align-items-center">
          <h5 class="mb-0"><i class="fas fa-money-check me-2"></i>{{ '::SalaryComponents' | abpLocalization }}</h5>
          <button class="btn btn-primary btn-sm" (click)="showForm = !showForm">
            <i class="fas fa-plus me-1"></i>{{ '::New' | abpLocalization }}
          </button>
        </div>
        <div class="card-body">
          @if (showForm) {
            <div class="border rounded p-3 mb-3 bg-light">
              <div class="row g-2">
                <div class="col-md-3">
                  <label class="form-label">{{ '::Name' | abpLocalization }}</label>
                  <input class="form-control form-control-sm" [(ngModel)]="newItem.name" />
                </div>
                <div class="col-md-2">
                  <label class="form-label">{{ '::Type' | abpLocalization }}</label>
                  <select class="form-select form-select-sm" [(ngModel)]="newItem.componentType">
                    <option [ngValue]="0">{{ '::Earning' | abpLocalization }}</option>
                    <option [ngValue]="1">{{ '::Deduction' | abpLocalization }}</option>
                  </select>
                </div>
                <div class="col-md-2">
                  <label class="form-label">{{ '::Statutory' | abpLocalization }}</label>
                  <div><input type="checkbox" [(ngModel)]="newItem.isStatutory" /></div>
                </div>
                <div class="col-md-2">
                  <label class="form-label">{{ '::Taxable' | abpLocalization }}</label>
                  <div><input type="checkbox" [(ngModel)]="newItem.isTaxApplicable" /></div>
                </div>
                <div class="col-md-3 d-flex align-items-end">
                  <button class="btn btn-primary btn-sm" (click)="save()"><i class="fas fa-save me-1"></i>{{ '::Save' | abpLocalization }}</button>
                </div>
              </div>
            </div>
          }
          @if (items().length === 0) {
            <div class="text-center text-muted py-4">
              <i class="fas fa-money-check fa-2x mb-2"></i>
              <p>{{ '::NoSalaryComponentsYet' | abpLocalization }}</p>
            </div>
          } @else {
            <table class="table table-hover table-sm">
              <thead><tr>
                <th>{{ '::Name' | abpLocalization }}</th>
                <th>{{ '::Type' | abpLocalization }}</th>
                <th>{{ '::Statutory' | abpLocalization }}</th>
                <th>{{ '::Taxable' | abpLocalization }}</th>
                <th></th>
              </tr></thead>
              <tbody>
                @for (item of items(); track item.id) {
                  <tr>
                    <td>{{ item.name }}</td>
                    <td><span [class]="'badge ' + (item.componentType === 0 ? 'bg-success' : 'bg-warning')">{{ item.componentType === 0 ? 'Earning' : 'Deduction' }}</span></td>
                    <td><i [class]="item.isStatutory ? 'fas fa-check text-primary' : 'fas fa-times text-muted'"></i></td>
                    <td><i [class]="item.isTaxApplicable ? 'fas fa-check text-success' : 'fas fa-times text-muted'"></i></td>
                    <td>
                      @if (item.id) {
                        <button class="btn btn-outline-danger btn-sm" (click)="remove(item.id)"><i class="fas fa-trash"></i></button>
                      }
                    </td>
                  </tr>
                }
              </tbody>
            </table>
          }
        </div>
      </div>
    </div>
  `
})
export class SalaryComponentListComponent implements OnInit {
  private service = inject(SalaryComponentService);
  private confirmation = inject(ConfirmationService);
  private toaster = inject(ToasterService);

  items = signal<SalaryComponentDto[]>([]);
  showForm = false;
  newItem: CreateUpdateSalaryComponentDto = { name: '', componentType: 0, isStatutory: false, isTaxApplicable: true };

  ngOnInit() { this.load(); }

  load() {
    this.service.getList({ skipCount: 0, maxResultCount: 100, sorting: '' }).subscribe({
      next: res => this.items.set(res.items ?? []),
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  save() {
    if (!this.newItem.name) return;
    this.service.create(this.newItem).subscribe({
      next: () => { this.toaster.success('MyERP::SuccessfullySaved'); this.showForm = false; this.newItem = { name: '', componentType: 0, isStatutory: false, isTaxApplicable: true }; this.load(); },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'))
    });
  }

  remove(id: string) {
    this.confirmation.warn('MyERP::AreYouSure', 'MyERP::AreYouSure').subscribe(status => {
      if (status !== Confirmation.Status.confirm) return;
      this.service.delete(id).subscribe({
        next: () => { this.toaster.success('MyERP::SuccessfullyDeleted'); this.load(); },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::DeleteFailed')),
      });
    });
  }
}
