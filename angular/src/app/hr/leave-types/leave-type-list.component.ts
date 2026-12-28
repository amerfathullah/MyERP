import { Component, inject, signal, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { LocalizationPipe , LocalizationService } from '@abp/ng.core';
import { LeaveTypeService } from '../../proxy/human-resources/leave-type.service';
import type { CreateUpdateLeaveTypeDto, LeaveTypeDetailDto } from '../../proxy/human-resources/models';
import { Confirmation, ToasterService , ConfirmationService } from '@abp/ng.theme.shared';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  standalone: true,
  selector: 'app-leave-type-list',
  imports: [CommonModule, FormsModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <div class="container-fluid my-3">
      <div class="card">
        <div class="card-header d-flex justify-content-between align-items-center">
          <h5 class="mb-0"><i class="fas fa-calendar-minus me-2"></i>{{ '::LeaveTypes' | abpLocalization }}</h5>
          <button class="btn btn-primary btn-sm" (click)="openNewForm()">
            <i class="fas fa-plus me-1"></i>{{ '::New' | abpLocalization }}
          </button>
        </div>
        <div class="card-body">
          @if (showForm) {
            <div class="border rounded p-3 mb-3 bg-light">
              <div class="row g-2">
                <div class="col-md-4">
                  <label class="form-label">{{ '::Name' | abpLocalization }}</label>
                  <input class="form-control form-control-sm" [(ngModel)]="newItem.name" />
                </div>
                <div class="col-md-3">
                  <label class="form-label">{{ '::MaxDays' | abpLocalization }}</label>
                  <input class="form-control form-control-sm" type="number" min="0" [(ngModel)]="newItem.maxDaysAllowed" />
                </div>
                <div class="col-md-2">
                  <label class="form-label">{{ '::IsPaid' | abpLocalization }}</label>
                  <div><input type="checkbox" [(ngModel)]="newItem.isPaidLeave" /></div>
                </div>
                <div class="col-md-2">
                  <label class="form-label">{{ '::CarryForward' | abpLocalization }}</label>
                  <div><input type="checkbox" [(ngModel)]="newItem.allowCarryForward" /></div>
                </div>
                <div class="col-md-1 d-flex align-items-end gap-1">
                  <button class="btn btn-primary btn-sm" (click)="save()" [disabled]="saving"><i class="fas fa-save"></i></button>
                  <button class="btn btn-outline-secondary btn-sm" (click)="cancelForm()"><i class="fas fa-times"></i></button>
                </div>
              </div>
            </div>
          }
          @if (items().length === 0) {
            <div class="text-center text-muted py-4">
              <i class="fas fa-calendar-minus fa-2x mb-2"></i>
              <p>{{ '::NoLeaveTypesYet' | abpLocalization }}</p>
            </div>
          } @else {
            <table class="table table-hover table-sm">
              <thead><tr>
                <th>{{ '::Name' | abpLocalization }}</th>
                <th>{{ '::MaxDays' | abpLocalization }}</th>
                <th>{{ '::IsPaid' | abpLocalization }}</th>
                <th>{{ '::CarryForward' | abpLocalization }}</th>
                <th></th>
              </tr></thead>
              <tbody>
                @for (item of items(); track item.id) {
                  <tr>
                    <td>{{ item.name }}</td>
                    <td>{{ item.maxDaysAllowed }}</td>
                    <td><i [class]="item.isPaidLeave ? 'fas fa-check text-success' : 'fas fa-times text-muted'"></i></td>
                    <td><i [class]="item.allowCarryForward ? 'fas fa-check text-success' : 'fas fa-times text-muted'"></i></td>
                    <td>
                      @if (item.id) {
                        <div class="btn-group btn-group-sm">
                          <button class="btn btn-outline-primary" (click)="edit(item)" [title]="'::Edit' | abpLocalization"><i class="fas fa-edit"></i></button>
                          <button class="btn btn-outline-danger" (click)="remove(item.id)" [title]="'::Delete' | abpLocalization"><i class="fas fa-trash"></i></button>
                        </div>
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
export class LeaveTypeListComponent implements OnInit {
  private leaveTypeService = inject(LeaveTypeService);
  private localization = inject(LocalizationService);
  private confirmation = inject(ConfirmationService);
  private toaster = inject(ToasterService);

  items = signal<LeaveTypeDetailDto[]>([]);
  showForm = false;
  saving = false;
  editingId: string | null = null;
  newItem: CreateUpdateLeaveTypeDto = { name: '', maxDaysAllowed: 12, isPaidLeave: true, allowCarryForward: false };

  l(key: string) { return this.localization.instant(key); }

  ngOnInit() { this.load(); }

  load() {
    this.leaveTypeService.getList({ skipCount: 0, maxResultCount: 100, sorting: '' }).subscribe({
      next: res => this.items.set(res.items ?? []),
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  openNewForm() {
    this.editingId = null;
    this.newItem = { name: '', maxDaysAllowed: 12, isPaidLeave: true, allowCarryForward: false };
    this.showForm = !this.showForm;
  }

  edit(item: LeaveTypeDetailDto) {
    this.editingId = item.id ?? null;
    this.newItem = {
      name: item.name ?? '',
      maxDaysAllowed: item.maxDaysAllowed ?? 0,
      requiresApproval: item.requiresApproval ?? true,
      allowCarryForward: item.allowCarryForward ?? false,
      maxCarryForwardDays: item.maxCarryForwardDays ?? 0,
      carryForwardExpiryMonths: item.carryForwardExpiryMonths ?? 0,
      isPaidLeave: item.isPaidLeave ?? true,
      includeHolidays: item.includeHolidays ?? false,
      allowNegativeBalance: item.allowNegativeBalance ?? false,
    };
    this.showForm = true;
  }

  cancelForm() {
    this.showForm = false;
    this.editingId = null;
  }

  save() {
    const trimmedName = (this.newItem.name ?? '').trim();
    if (!trimmedName || this.saving) return;
    if ((this.newItem.maxDaysAllowed ?? 0) < 0) {
      this.toaster.error('::AmountMustBePositive');
      return;
    }

    const payload: CreateUpdateLeaveTypeDto = {
      ...this.newItem,
      name: trimmedName,
    };
    this.saving = true;
    const req$ = this.editingId
      ? this.leaveTypeService.update(this.editingId, payload)
      : this.leaveTypeService.create(payload);

    req$.subscribe({
      next: () => {
        this.toaster.success(this.editingId ? '::SuccessfullyUpdated' : '::SuccessfullyCreated');
        this.showForm = false;
        this.editingId = null;
        this.saving = false;
        this.newItem = { name: '', maxDaysAllowed: 12, isPaidLeave: true, allowCarryForward: false };
        this.load();
      },
      error: (err: any) => {
        this.saving = false;
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      }
    });
  }

  remove(id: string) {
    this.confirmation.warn('::DeleteConfirmation', '::AreYouSure').subscribe(status => {
      if (status !== Confirmation.Status.confirm) return;
      this.leaveTypeService.delete(id).subscribe({
        next: () => { this.toaster.success(this.l('::SuccessfullyDeleted')); this.load(); },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::DeleteFailed')),
      });
    });
  }
}
