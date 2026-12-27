import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { RouterModule } from '@angular/router';
import { FormsModule } from '@angular/forms';
import { LocalizationPipe } from '@abp/ng.core';
import { CouponCodeService } from '../../proxy/sales/coupon-code.service';
import { PricingRuleService } from '../../proxy/sales/pricing-rule.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import type {
  CouponCodeDto,
  CouponValidationResultDto,
  GetCouponCodeListDto,
  UpdateCouponCodeDto,
} from '../../proxy/sales/models';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { PaginationComponent, type PageEvent } from '../../shared/components/pagination/pagination.component';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';
import { todayLocalDate } from '../../shared/utils/date-defaults.util';

@Component({
  selector: 'app-coupon-code-list',
  standalone: true,
  imports: [CommonModule, RouterModule, FormsModule, LocalizationPipe, PaginationComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <div class="container-fluid">
      <div class="card">
        <div class="card-header d-flex justify-content-between align-items-center flex-wrap gap-2">
          <h5 class="mb-0">{{ '::CouponCodes' | abpLocalization }}</h5>
          <div class="d-flex gap-2 flex-wrap">
            <input type="text" class="form-control form-control-sm" style="width:200px"
              [(ngModel)]="searchTerm" (keyup.enter)="onFilterChange()" [placeholder]="'::Placeholder:Search' | abpLocalization" />
            <select class="form-select form-select-sm" style="width:140px" [(ngModel)]="typeFilter" (ngModelChange)="onFilterChange()">
              <option value="">{{ '::AllTypes' | abpLocalization }}</option>
              <option value="0">{{ '::Promotional' | abpLocalization }}</option>
              <option value="1">{{ '::GiftCard' | abpLocalization }}</option>
            </select>
            <select class="form-select form-select-sm" style="width:130px" [(ngModel)]="statusFilter" (ngModelChange)="onFilterChange()">
              <option value="">{{ '::AllStatuses' | abpLocalization }}</option>
              <option value="true">{{ '::Active' | abpLocalization }}</option>
              <option value="false">{{ '::Disabled' | abpLocalization }}</option>
            </select>
            <button class="btn btn-primary btn-sm" (click)="openCreateForm()">
              <i class="fa fa-plus me-1"></i>{{ '::NewCoupon' | abpLocalization }}
            </button>
          </div>
        </div>

        @if (showForm) {
          <div class="card-body border-bottom bg-light">
            <h6 class="mb-2">{{ (editingId ? '::EditCoupon' : '::NewCoupon') | abpLocalization }}</h6>
            <div class="row g-2">
              @if (!editingId) {
                <div class="col-md-2">
                  <label class="form-label small">{{ '::CustomCodeOptional' | abpLocalization }}</label>
                  <input type="text" class="form-control form-control-sm" [(ngModel)]="form.code" maxlength="50" />
                </div>
              }
              <div class="col-md-2">
                <label class="form-label small">{{ '::CouponName' | abpLocalization }} *</label>
                <input type="text" class="form-control form-control-sm" [(ngModel)]="form.couponName" />
              </div>
              <div class="col-md-2">
                <label class="form-label small">{{ '::CouponType' | abpLocalization }}</label>
                <select class="form-select form-select-sm" [(ngModel)]="form.couponType" (ngModelChange)="onCouponTypeChange($event)" [disabled]="!!editingId">
                  <option [ngValue]="0">{{ '::Promotional' | abpLocalization }}</option>
                  <option [ngValue]="1">{{ '::GiftCard' | abpLocalization }}</option>
                </select>
              </div>
              @if (form.couponType === 1) {
                <div class="col-md-2">
                  <label class="form-label small">{{ '::Customer' | abpLocalization }} *</label>
                  <select class="form-select form-select-sm" [(ngModel)]="form.customerId">
                    <option value="">{{ '::SelectCustomer' | abpLocalization }}</option>
                    @for (c of customers(); track c.id) {
                      <option [value]="c.id">{{ c.name }}</option>
                    }
                  </select>
                </div>
              }
              <div class="col-md-2">
                <label class="form-label small">{{ '::PricingRule' | abpLocalization }} *</label>
                <select class="form-select form-select-sm" [(ngModel)]="form.pricingRuleId">
                  <option value="">—</option>
                  @for (rule of pricingRules(); track rule.id) {
                    <option [value]="rule.id">{{ rule.title || rule.id }}</option>
                  }
                </select>
              </div>
              <div class="col-md-1">
                <label class="form-label small">{{ '::MaxUses' | abpLocalization }}</label>
                <input type="number" class="form-control form-control-sm" min="0" [(ngModel)]="form.maximumUse" [disabled]="form.couponType === 1" />
              </div>
              <div class="col-md-1">
                <label class="form-label small">{{ '::MaxUsePerCustomer' | abpLocalization }}</label>
                <input type="number" class="form-control form-control-sm" min="0" [(ngModel)]="form.maximumUsePerCustomer" />
              </div>
              <div class="col-md-2">
                <label class="form-label small">{{ '::ValidFrom' | abpLocalization }}</label>
                <input type="date" class="form-control form-control-sm" [(ngModel)]="form.validFrom" />
              </div>
              <div class="col-md-2">
                <label class="form-label small">{{ '::ValidUpto' | abpLocalization }}</label>
                <input type="date" class="form-control form-control-sm" [(ngModel)]="form.validUpto" />
              </div>
              <div class="col-md-4">
                <label class="form-label small">{{ '::Description' | abpLocalization }}</label>
                <input type="text" class="form-control form-control-sm" [(ngModel)]="form.description" />
              </div>
              <div class="col-md-2 d-flex align-items-end gap-1">
                <button class="btn btn-success btn-sm" (click)="saveForm()"
                  [disabled]="!form.couponName || !form.pricingRuleId || (form.couponType === 1 && !form.customerId)">
                  <i class="fa fa-check me-1"></i>{{ '::Save' | abpLocalization }}
                </button>
                <button class="btn btn-outline-secondary btn-sm" (click)="cancelForm()">
                  {{ '::Cancel' | abpLocalization }}
                </button>
              </div>
            </div>
          </div>
        }

        <div class="card-body p-0">
          @if (coupons().length === 0) {
            <div class="text-center py-5">
              <i class="fa fa-ticket fa-3x text-muted mb-3"></i>
              <p class="text-muted mb-3">{{ '::NoCouponCodesYet' | abpLocalization }}</p>
              <button class="btn btn-outline-primary btn-sm" (click)="openCreateForm()">
                <i class="fa fa-plus me-1"></i>{{ '::NewCoupon' | abpLocalization }}
              </button>
            </div>
          } @else {
            <table class="table table-hover align-middle mb-0">
              <thead>
                <tr>
                  <th>{{ '::Code' | abpLocalization }}</th>
                  <th>{{ '::CouponName' | abpLocalization }}</th>
                  <th>{{ '::CouponType' | abpLocalization }}</th>
                  <th>{{ '::PricingRule' | abpLocalization }}</th>
                  <th>{{ '::Customer' | abpLocalization }}</th>
                  <th>{{ '::Usage' | abpLocalization }}</th>
                  <th>{{ '::Validity' | abpLocalization }}</th>
                  <th>{{ '::Status' | abpLocalization }}</th>
                  <th class="text-end">{{ '::Actions' | abpLocalization }}</th>
                </tr>
              </thead>
              <tbody>
                @for (coupon of coupons(); track coupon.id) {
                  <tr>
                    <td><code class="text-primary fw-semibold">{{ coupon.code }}</code></td>
                    <td>{{ coupon.couponName }}</td>
                    <td>
                      <span class="badge" [ngClass]="coupon.couponType === 0 ? 'bg-info text-dark' : 'bg-warning text-dark'">
                        {{ (coupon.couponType === 0 ? '::Promotional' : '::GiftCard') | abpLocalization }}
                      </span>
                    </td>
                    <td class="small">{{ coupon.pricingRuleTitle || coupon.pricingRuleId }}</td>
                    <td class="small text-muted">{{ coupon.customerName || '—' }}</td>
                    <td>
                      <span [class.text-danger]="(coupon.used ?? 0) >= (coupon.maximumUse ?? 0) && (coupon.maximumUse ?? 0) > 0">
                        {{ coupon.used ?? 0 }} / {{ coupon.maximumUse || '∞' }}
                      </span>
                      @if ((coupon.maximumUsePerCustomer ?? 0) > 0) {
                        <div class="small text-muted">{{ coupon.maximumUsePerCustomer }}/cust</div>
                      }
                    </td>
                    <td>
                      @if (coupon.validFrom || coupon.validUpto) {
                        <small class="text-muted">
                          {{ coupon.validFrom | date:'dd/MM/yyyy' }} – {{ coupon.validUpto | date:'dd/MM/yyyy' }}
                        </small>
                      } @else {
                        <small class="text-muted">{{ '::NoExpiry' | abpLocalization }}</small>
                      }
                    </td>
                    <td>
                      @if (coupon.isEnabled) {
                        <span class="badge bg-success">{{ '::Active' | abpLocalization }}</span>
                      } @else {
                        <span class="badge bg-secondary">{{ '::Disabled' | abpLocalization }}</span>
                      }
                    </td>
                    <td class="text-end text-nowrap">
                      <div class="btn-group btn-group-sm">
                        <button class="btn btn-outline-primary" (click)="startEdit(coupon)" [title]="'::Edit' | abpLocalization">
                          <i class="fa fa-edit"></i>
                        </button>
                        @if ((coupon.used ?? 0) > 0) {
                          <button class="btn btn-outline-warning" (click)="reverseUsage(coupon)" [title]="'::ReverseUsage' | abpLocalization">
                            <i class="fa fa-undo"></i>
                          </button>
                        }
                        <button class="btn btn-outline-secondary" (click)="toggle(coupon)" [title]="coupon.isEnabled ? 'Disable' : 'Enable'">
                          <i class="fa" [class.fa-toggle-on]="coupon.isEnabled" [class.fa-toggle-off]="!coupon.isEnabled"></i>
                        </button>
                        @if ((coupon.used ?? 0) === 0) {
                          <button class="btn btn-outline-danger" (click)="remove(coupon)" [title]="'::Delete' | abpLocalization">
                            <i class="fa fa-trash"></i>
                          </button>
                        }
                      </div>
                    </td>
                  </tr>
                }
              </tbody>
            </table>
          }
        </div>

        @if (totalCount() > pageSize) {
          <div class="card-footer">
            <app-pagination [totalCount]="totalCount()" [pageSize]="pageSize" [currentPage]="currentPage()" (pageChange)="onPageChange($event)" />
          </div>
        }
      </div>

      <div class="card mt-3">
        <div class="card-header">
          <h6 class="mb-0"><i class="fa fa-check-circle me-2"></i>{{ '::ValidateCoupon' | abpLocalization }}</h6>
        </div>
        <div class="card-body">
          <div class="row g-2 align-items-end">
            <div class="col-md-3">
              <label class="form-label small">{{ '::Code' | abpLocalization }}</label>
              <input type="text" class="form-control form-control-sm" [(ngModel)]="testCouponCode" />
            </div>
            <div class="col-md-3">
              <label class="form-label small">{{ '::Customer' | abpLocalization }}</label>
              <select class="form-select form-select-sm" [(ngModel)]="testCustomerId">
                <option value="">{{ '::SelectCustomer' | abpLocalization }}</option>
                @for (c of customers(); track c.id) {
                  <option [value]="c.id">{{ c.name }}</option>
                }
              </select>
            </div>
            <div class="col-md-2">
              <label class="form-label small">{{ '::Date' | abpLocalization }}</label>
              <input type="date" class="form-control form-control-sm" [(ngModel)]="testDate" />
            </div>
            <div class="col-md-4 d-flex gap-2">
              <button class="btn btn-outline-primary btn-sm"
                [disabled]="validatingCoupon() || !testCouponCode.trim()"
                (click)="validatePreview()">
                <i class="fa fa-search me-1"></i>{{ '::ValidateOnly' | abpLocalization }}
              </button>
              <button class="btn btn-primary btn-sm"
                [disabled]="validatingCoupon() || !testCouponCode.trim() || !testCustomerId"
                (click)="validateAndApply()">
                <i class="fa fa-check me-1"></i>{{ '::ApplyCoupon' | abpLocalization }}
              </button>
            </div>
          </div>
          @if (previewResult()) {
            <div class="alert mt-2 mb-0 py-2 small" [ngClass]="previewResult()!.isValid ? 'alert-success' : 'alert-warning'">
              @if (previewResult()!.isValid) {
                <strong>{{ '::CouponValid' | abpLocalization }}:</strong>
                {{ previewResult()!.pricingRuleTitle }}
                @if ((previewResult()!.discountPercentage ?? 0) > 0) {
                  ({{ previewResult()!.discountPercentage }}%)
                } @else if ((previewResult()!.discountAmount ?? 0) > 0) {
                  ({{ previewResult()!.discountAmount | number:'1.2-2' }})
                }
              } @else {
                {{ previewResult()!.reason }}
              }
            </div>
          }
          @if (appliedPricingRuleId()) {
            <div class="alert alert-success mt-2 mb-0 py-2 small">
              {{ '::PricingRule' | abpLocalization }}: <code>{{ appliedPricingRuleId() }}</code>
            </div>
          }
        </div>
      </div>
    </div>
  `
})
export class CouponCodeListComponent implements OnInit {
  private couponCodeService = inject(CouponCodeService);
  private pricingRuleService = inject(PricingRuleService);
  private customerService = inject(CustomerService);
  private companyContext = inject(CompanyContextService, { optional: true });
  private toaster = inject(ToasterService);
  private confirmation = inject(ConfirmationService);

  coupons = signal<CouponCodeDto[]>([]);
  pricingRules = signal<any[]>([]);
  customers = signal<{ id: string; name: string }[]>([]);
  totalCount = signal(0);
  currentPage = signal(0);
  pageSize = 10;

  searchTerm = '';
  typeFilter = '';
  statusFilter = '';

  showForm = false;
  editingId: string | null = null;
  form: any = this.emptyForm();

  testCouponCode = '';
  testCustomerId = '';
  testDate = todayLocalDate();
  validatingCoupon = signal(false);
  appliedPricingRuleId = signal<string | null>(null);
  previewResult = signal<CouponValidationResultDto | null>(null);

  private emptyForm() {
    return {
      code: '',
      couponName: '',
      couponType: 0,
      maximumUse: 0,
      maximumUsePerCustomer: 0,
      validFrom: '',
      validUpto: '',
      pricingRuleId: '',
      customerId: '',
      description: '',
    };
  }

  ngOnInit() {
    this.loadData();
    this.pricingRuleService.getList({ maxResultCount: 200, skipCount: 0, sorting: '' } as any).subscribe({
      next: (res) => this.pricingRules.set((res.items ?? []).filter((r: any) => !r.isDisabled)),
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')),
    });
    this.customerService.getList({ maxResultCount: 200, skipCount: 0 } as any).subscribe({
      next: (res: any) => this.customers.set((res.items ?? []).filter((c: any) => c.isActive !== false).map((c: any) => ({ id: c.id, name: c.name }))),
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')),
    });
  }

  onFilterChange() {
    this.currentPage.set(0);
    this.loadData();
  }

  openCreateForm() {
    this.editingId = null;
    this.form = this.emptyForm();
    this.showForm = !this.showForm;
  }

  startEdit(coupon: CouponCodeDto) {
    this.editingId = coupon.id ?? null;
    this.form = {
      code: coupon.code ?? '',
      couponName: coupon.couponName ?? '',
      couponType: coupon.couponType ?? 0,
      maximumUse: coupon.maximumUse ?? 0,
      maximumUsePerCustomer: coupon.maximumUsePerCustomer ?? 0,
      validFrom: coupon.validFrom ? coupon.validFrom.substring(0, 10) : '',
      validUpto: coupon.validUpto ? coupon.validUpto.substring(0, 10) : '',
      pricingRuleId: coupon.pricingRuleId ?? '',
      customerId: coupon.customerId ?? '',
      description: coupon.description ?? '',
    };
    this.showForm = true;
  }

  cancelForm() {
    this.showForm = false;
    this.editingId = null;
    this.form = this.emptyForm();
  }

  onCouponTypeChange(type: number) {
    if (type === 1) {
      this.form.maximumUse = 1;
    } else {
      this.form.customerId = '';
    }
  }

  loadData() {
    const params: GetCouponCodeListDto = {
      skipCount: this.currentPage() * this.pageSize,
      maxResultCount: this.pageSize,
      sorting: '',
    };
    const companyId = this.companyContext?.currentCompanyId();
    if (companyId) params.companyId = companyId;
    if (this.searchTerm) params.filter = this.searchTerm;
    if (this.typeFilter !== '') params.couponType = Number(this.typeFilter);
    if (this.statusFilter !== '') params.isEnabled = this.statusFilter === 'true';

    this.couponCodeService.getList(params).subscribe({
      next: (res) => {
        this.coupons.set(res.items ?? []);
        this.totalCount.set(res.totalCount ?? 0);
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')),
    });
  }

  saveForm() {
    if (this.editingId) {
      const dto: UpdateCouponCodeDto = {
        couponName: this.form.couponName,
        pricingRuleId: this.form.pricingRuleId,
        maximumUse: this.form.couponType === 1 ? 1 : (Number(this.form.maximumUse) || 0),
        maximumUsePerCustomer: Number(this.form.maximumUsePerCustomer) || 0,
        customerId: this.form.couponType === 1 ? (this.form.customerId || null) : null,
        validFrom: this.form.validFrom || null,
        validUpto: this.form.validUpto || null,
        description: this.form.description || null,
      };
      this.couponCodeService.update(this.editingId, dto).subscribe({
        next: () => {
          this.toaster.success('::SuccessfullyUpdated');
          this.cancelForm();
          this.loadData();
        },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
      return;
    }

    this.create();
  }

  create() {
    const companyId = this.companyContext?.currentCompanyId() || undefined;
    const dto: any = {
      code: this.form.code?.trim() || undefined,
      couponName: this.form.couponName,
      couponType: +this.form.couponType,
      companyId,
      maximumUse: this.form.couponType === 1 ? 1 : (Number(this.form.maximumUse) || 0),
      maximumUsePerCustomer: Number(this.form.maximumUsePerCustomer) || 0,
      pricingRuleId: this.form.pricingRuleId || undefined,
      customerId: this.form.couponType === 1 ? (this.form.customerId || undefined) : undefined,
      validFrom: this.form.validFrom || undefined,
      validUpto: this.form.validUpto || undefined,
      description: this.form.description || undefined,
    };
    this.couponCodeService.create(dto as any).subscribe({
      next: () => {
        this.toaster.success('::SuccessfullyCreated');
        this.cancelForm();
        this.loadData();
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'))
    });
  }

  toggle(coupon: CouponCodeDto) {
    if (!coupon.id) return;
    this.couponCodeService.toggle(coupon.id).subscribe({
      next: () => { this.toaster.success(coupon.isEnabled ? '::Disabled' : '::Enabled'); this.loadData(); },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'))
    });
  }

  reverseUsage(coupon: CouponCodeDto) {
    if (!coupon.code) return;
    this.couponCodeService.reverseUsage(coupon.code).subscribe({
      next: () => {
        this.toaster.success('::SuccessfullyUpdated');
        this.loadData();
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  validatePreview() {
    const code = this.testCouponCode.trim();
    if (!code) return;
    this.validatingCoupon.set(true);
    this.previewResult.set(null);
    this.couponCodeService.validatePreview(code, this.testCustomerId || undefined, this.testDate).subscribe({
      next: (res) => {
        this.validatingCoupon.set(false);
        this.previewResult.set(res);
      },
      error: (err: any) => {
        this.validatingCoupon.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      },
    });
  }

  validateAndApply() {
    const code = this.testCouponCode.trim();
    if (!code || !this.testCustomerId) return;
    this.validatingCoupon.set(true);
    this.appliedPricingRuleId.set(null);
    this.couponCodeService.validateAndApply(code, this.testCustomerId, this.testDate).subscribe({
      next: (pricingRuleId) => {
        this.validatingCoupon.set(false);
        this.appliedPricingRuleId.set(pricingRuleId ? pricingRuleId.replace(/^"|"$/g, '') : null);
        this.toaster.success('::SuccessfullyUpdated');
        this.loadData();
      },
      error: (err: any) => {
        this.validatingCoupon.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      },
    });
  }

  remove(coupon: CouponCodeDto) {
    if (!coupon.id) return;
    this.confirmation.warn('::DeleteConfirmation', '::AreYouSure').subscribe(status => {
      if (status !== Confirmation.Status.confirm) return;
      this.couponCodeService.delete(coupon.id!).subscribe({
        next: () => { this.toaster.success('::SuccessfullyDeleted'); this.loadData(); },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'))
      });
    });
  }

  onPageChange(event: PageEvent) {
    this.currentPage.set(event.pageIndex);
    this.loadData();
  }
}
