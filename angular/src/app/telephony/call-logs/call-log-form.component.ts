import { Component, OnInit, inject, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormBuilder, FormGroup, ReactiveFormsModule, Validators } from '@angular/forms';
import { Router, ActivatedRoute, RouterModule } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { LocalizationPipe } from '@abp/ng.core';
import { CallLogService } from '../../proxy/telephony/call-log.service';
import { TelephonyCallTypeService } from '../../proxy/telephony/telephony-call-type.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { EmployeeService } from '../../proxy/human-resources/employee.service';
import { TelephonyCallTypeDto } from '../../proxy/telephony/models';
import type { CustomerDto } from '../../proxy/sales/models';
import type { EmployeeDto } from '../../proxy/human-resources/models';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-call-log-form',
  standalone: true,
  imports: [CommonModule, ReactiveFormsModule, RouterModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <div class="card">
      <div class="card-header">
        <h5 class="card-title mb-0">{{ (isEdit ? '::EditCallLog' : '::NewCallLog') | abpLocalization }}</h5>
      </div>
      <div class="card-body">
        <form [formGroup]="form" (ngSubmit)="save()">
          <div class="row">
            <div class="col-md-4 mb-3">
              <label class="form-label">{{ '::CallId' | abpLocalization }} *</label>
              <input type="text" class="form-control" formControlName="callId" [readonly]="isEdit" [placeholder]="'::Placeholder:UniqueCallId' | abpLocalization">
            </div>

            <div class="col-md-4 mb-3">
              <label class="form-label">{{ '::FromCaller' | abpLocalization }} *</label>
              <input type="text" class="form-control" formControlName="from" [placeholder]="'::Placeholder:PhoneFromSample' | abpLocalization">
            </div>

            <div class="col-md-4 mb-3">
              <label class="form-label">{{ '::ToReceiver' | abpLocalization }} *</label>
              <input type="text" class="form-control" formControlName="to" [placeholder]="'::Placeholder:PhoneToSample' | abpLocalization">
            </div>
          </div>

          <div class="row">
            <div class="col-md-4 mb-3">
              <label class="form-label">{{ '::Direction' | abpLocalization }} *</label>
              <select class="form-select" formControlName="callDirection">
                <option [ngValue]="0">{{ '::Incoming' | abpLocalization }}</option>
                <option [ngValue]="1">{{ '::Outgoing' | abpLocalization }}</option>
              </select>
            </div>

            <div class="col-md-4 mb-3">
              <label class="form-label">{{ '::Status' | abpLocalization }} *</label>
              <select class="form-select" formControlName="status">
                <option [ngValue]="0">{{ '::Ringing' | abpLocalization }}</option>
                <option [ngValue]="1">{{ '::InProgress' | abpLocalization }}</option>
                <option [ngValue]="2">{{ '::Completed' | abpLocalization }}</option>
                <option [ngValue]="3">{{ '::Failed' | abpLocalization }}</option>
                <option [ngValue]="4">{{ '::Busy' | abpLocalization }}</option>
                <option [ngValue]="5">{{ '::NoAnswer' | abpLocalization }}</option>
                <option [ngValue]="6">{{ '::Queued' | abpLocalization }}</option>
                <option [ngValue]="7">{{ '::Cancelled' | abpLocalization }}</option>
              </select>
            </div>

            <div class="col-md-4 mb-3">
              <label class="form-label">{{ '::CallType' | abpLocalization }}</label>
              <select class="form-select" formControlName="telephonyCallTypeId">
                <option [ngValue]="null">-- {{ '::None' | abpLocalization }} --</option>
                @for (type of callTypes; track type.id) {
                  <option [ngValue]="type.id">{{ type.callTypeName }}</option>
                }
              </select>
            </div>
          </div>

          <div class="row">
            <div class="col-md-4 mb-3">
              <label class="form-label">{{ '::DurationSeconds' | abpLocalization }}</label>
              <input type="number" class="form-control" formControlName="duration">
            </div>

            <div class="col-md-8 mb-3">
              <label class="form-label">{{ '::RecordingUrl' | abpLocalization }}</label>
              <input type="text" class="form-control" formControlName="recordingUrl" placeholder="https://...">
            </div>
          </div>

          <div class="row">
            <div class="col-md-4 mb-3">
              <label class="form-label">{{ '::Customer' | abpLocalization }}</label>
              <select class="form-select" formControlName="customerId">
                <option [ngValue]="null">-- {{ '::None' | abpLocalization }} --</option>
                @for (c of customers(); track c.id) {
                  <option [ngValue]="c.id">{{ c.name }}</option>
                }
              </select>
            </div>

            <div class="col-md-4 mb-3">
              <label class="form-label">{{ '::Employee' | abpLocalization }}</label>
              <select class="form-select" formControlName="callReceivedByEmployeeId">
                <option [ngValue]="null">-- {{ '::None' | abpLocalization }} --</option>
                @for (emp of employees(); track emp.id) {
                  <option [ngValue]="emp.id">{{ emp.fullName || emp.firstName || emp.employeeId }}</option>
                }
              </select>
            </div>

            <div class="col-md-4 mb-3">
              <label class="form-label">{{ '::Medium' | abpLocalization }}</label>
              <input type="text" class="form-control" formControlName="medium" [placeholder]="'::Placeholder:TelephonyMediumExample' | abpLocalization">
            </div>
          </div>

          <div class="mb-4">
            <label class="form-label">{{ '::CallSummaryNotes' | abpLocalization }}</label>
            <textarea class="form-control" rows="4" formControlName="summary" [placeholder]="'::Placeholder:CallNotes' | abpLocalization"></textarea>
          </div>

          <div class="d-flex gap-2">
            <button type="submit" class="btn btn-primary" [disabled]="form.invalid">{{ '::Save' | abpLocalization }}</button>
            <a routerLink="/telephony/call-logs" class="btn btn-secondary">{{ '::Cancel' | abpLocalization }}</a>
          </div>
        </form>
      </div>
    </div>
  `
})
export class CallLogFormComponent implements OnInit {
  private fb = inject(FormBuilder);
  private service = inject(CallLogService);
  private callTypeService = inject(TelephonyCallTypeService);
  private customerService = inject(CustomerService, { optional: true });
  private employeeService = inject(EmployeeService, { optional: true });
  private router = inject(Router);
  private route = inject(ActivatedRoute);
  private toaster = inject(ToasterService);
  private companyContext = inject(CompanyContextService, { optional: true });

  form: FormGroup;
  isEdit = false;
  id: string | null = null;
  callTypes: TelephonyCallTypeDto[] = [];
  customers = signal<CustomerDto[]>([]);
  employees = signal<EmployeeDto[]>([]);

  constructor() {
    this.form = this.fb.group({
      callId: ['', [Validators.required, Validators.maxLength(128)]],
      from: ['', [Validators.required, Validators.maxLength(50)]],
      to: ['', [Validators.required, Validators.maxLength(50)]],
      callDirection: [0, Validators.required],
      status: [0, Validators.required],
      duration: [0],
      recordingUrl: ['', Validators.maxLength(1024)],
      medium: ['', Validators.maxLength(100)],
      customerId: [null],
      callReceivedByEmployeeId: [null],
      telephonyCallTypeId: [null],
      summary: ['', Validators.maxLength(4000)],
    });
  }

  ngOnInit() {
    this.customerService?.getList({ skipCount: 0, maxResultCount: 200, sorting: '' } as any).subscribe({
      next: res => this.customers.set(res.items ?? []),
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
    const companyId = this.companyContext?.currentCompanyId?.() || undefined;
    this.employeeService?.getList({ companyId, skipCount: 0, maxResultCount: 200, sorting: '' } as any).subscribe({
      next: res => this.employees.set(res.items ?? []),
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
    this.callTypeService.getList({ isActive: true, maxResultCount: 100 } as any).subscribe(res => {
      this.callTypes = res.items ?? [];

      this.id = this.route.snapshot.paramMap.get('id');
      if (this.id) {
        this.isEdit = true;
        this.service.get(this.id).subscribe(callLog => {
          this.form.patchValue({
            callId: callLog.callId,
            from: callLog.from,
            to: callLog.to,
            callDirection: callLog.callDirection,
            status: callLog.status,
            duration: callLog.duration,
            recordingUrl: callLog.recordingUrl,
            medium: callLog.medium,
            customerId: callLog.customerId,
            callReceivedByEmployeeId: callLog.callReceivedByEmployeeId,
            telephonyCallTypeId: callLog.telephonyCallTypeId,
            summary: callLog.summary,
          });

          if (callLog.telephonyCallTypeId && !this.callTypes.some(t => t.id === callLog.telephonyCallTypeId)) {
            this.callTypeService.get(callLog.telephonyCallTypeId).subscribe(existingType => {
              this.callTypes = [...this.callTypes, existingType];
            });
          }
        });
      }
    });
  }

  save() {
    if (this.form.invalid) return;
    const req = this.isEdit
      ? this.service.update(this.id!, this.form.value)
      : this.service.create(this.form.value);

    req.subscribe({
      next: () => {
        this.toaster.success('::SuccessfullySaved');
        this.router.navigate(['/telephony/call-logs']);
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::Failed')),
    });
  }
}
