import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { RouterModule } from '@angular/router';
import { FormsModule } from '@angular/forms';
import { LocalizationPipe } from '@abp/ng.core';
import { CouponCodeService } from '../../proxy/sales/coupon-code.service';
import { PricingRuleService } from '../../proxy/sales/pricing-rule.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { PaginationComponent } from '../../shared/components/pagination/pagination.component';

interface CouponCodeDto {
  id?: string;
  code?: string;
  couponName?: string;
  couponType?: number;
  pricingRuleId?: string;
  maximumUse?: number;
  used?: number;
  isEnabled?: boolean;
  validFrom?: string;
  validUpto?: string;
  customerId?: string;
  description?: string;
}

@Component({
  selector: 'app-coupon-code-list',
  standalone: true,
  imports: [CommonModule, RouterModule, FormsModule, LocalizationPipe, PaginationComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <div class="container-fluid">
      <div class="card">
        <div class="card-header d-flex justify-content-between align-items-center">
          <h5 class="mb-0">{{ '::CouponCodes' | abpLocalization }}</h5>
          <button class="btn btn-primary btn-sm" (click)="showCreateForm = !showCreateForm">
            <i class="fa fa-plus me-1"></i>{{ '::NewCoupon' | abpLocalization }}
          </button>
        </div>

        @if (showCreateForm) {
          <div class="card-body border-bottom bg-light">
            <div class="row g-3">
              <div class="col-md-2">
                <label class="form-label">{{ '::CouponName' | abpLocalization }}</label>
                <input type="text" class="form-control form-control-sm" [(ngModel)]="newCoupon.couponName" />
              </div>
              <div class="col-md-2">
                <label class="form-label">{{ '::CouponType' | abpLocalization }}</label>
                <select class="form-select form-select-sm" [(ngModel)]="newCoupon.couponType" (ngModelChange)="onCouponTypeChange($event)">
                  <option [ngValue]="0">Promotional</option>
                  <option [ngValue]="1">Gift Card</option>
                </select>
              </div>
              @if (newCoupon.couponType === 1) {
                <div class="col-md-2">
                  <label class="form-label">{{ '::Customer' | abpLocalization }} *</label>
                  <select class="form-select form-select-sm" [(ngModel)]="newCoupon.customerId">
                    <option value="">{{ '::SelectCustomer' | abpLocalization }}</option>
                    @for (c of customers(); track c.id) {
                      <option [value]="c.id">{{ c.name }}</option>
                    }
                  </select>
                </div>
              }
              <div class="col-md-2">
                <label class="form-label">{{ '::PricingRule' | abpLocalization }}</label>
                <select class="form-select form-select-sm" [(ngModel)]="newCoupon.pricingRuleId">
                  <option value="">—</option>
                  @for (rule of pricingRules(); track rule.id) {
                    <option [value]="rule.id">{{ rule.title || rule.id }}</option>
                  }
                </select>
              </div>
              <div class="col-md-1">
                <label class="form-label">{{ '::MaxUses' | abpLocalization }}</label>
                <input type="number" class="form-control form-control-sm" [(ngModel)]="newCoupon.maximumUse" [disabled]="newCoupon.couponType === 1" />
              </div>
              <div class="col-md-2">
                <label class="form-label">{{ '::ValidFrom' | abpLocalization }}</label>
                <input type="date" class="form-control form-control-sm" [(ngModel)]="newCoupon.validFrom" />
              </div>
              <div class="col-md-2">
                <label class="form-label">{{ '::ValidUpto' | abpLocalization }}</label>
                <input type="date" class="form-control form-control-sm" [(ngModel)]="newCoupon.validUpto" />
              </div>
              <div class="col-md-1 d-flex align-items-end">
                <button class="btn btn-success btn-sm w-100" (click)="create()" [disabled]="!newCoupon.couponName || (newCoupon.couponType === 1 && !newCoupon.customerId)">
                  <i class="fa fa-check"></i>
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
              <button class="btn btn-outline-primary btn-sm" (click)="showCreateForm = true">
                <i class="fa fa-plus me-1"></i>{{ '::NewCoupon' | abpLocalization }}
              </button>
            </div>
          } @else {
            <table class="table table-hover mb-0">
              <thead>
                <tr>
                  <th>{{ '::Code' | abpLocalization }}</th>
                  <th>{{ '::CouponName' | abpLocalization }}</th>
                  <th>{{ '::CouponType' | abpLocalization }}</th>
                  <th>{{ '::Usage' | abpLocalization }}</th>
                  <th>{{ '::Validity' | abpLocalization }}</th>
                  <th>{{ '::Status' | abpLocalization }}</th>
                  <th></th>
                </tr>
              </thead>
              <tbody>
                @for (coupon of coupons(); track coupon.id) {
                  <tr>
                    <td><code class="text-primary">{{ coupon.code }}</code></td>
                    <td>{{ coupon.couponName }}</td>
                    <td>
                      <span class="badge" [class.bg-info]="coupon.couponType === 0" [class.bg-warning]="coupon.couponType === 1">
                        {{ coupon.couponType === 0 ? 'Promotional' : 'Gift Card' }}
                      </span>
                    </td>
                    <td>
                      <span [class.text-danger]="(coupon.used ?? 0) >= (coupon.maximumUse ?? 0) && (coupon.maximumUse ?? 0) > 0">
                        {{ coupon.used ?? 0 }} / {{ coupon.maximumUse || '∞' }}
                      </span>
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
                    <td>
                      <div class="btn-group btn-group-sm">
                        @if ((coupon.used ?? 0) > 0) {
                          <button class="btn btn-outline-warning" (click)="reverseUsage(coupon)" [title]="'::ReverseUsage' | abpLocalization">
                            <i class="fa fa-undo"></i>
                          </button>
                        }
                        <button class="btn btn-outline-secondary" (click)="toggle(coupon)" [title]="coupon.isEnabled ? 'Disable' : 'Enable'">
                          <i class="fa" [class.fa-toggle-on]="coupon.isEnabled" [class.fa-toggle-off]="!coupon.isEnabled"></i>
                        </button>
                        <button class="btn btn-outline-danger" (click)="remove(coupon)">
                          <i class="fa fa-trash"></i>
                        </button>
                      </div>
                    </td>
                  </tr>
                }
              </tbody>
            </table>
          }
        </div>

        @if (totalCount() > 10) {
          <div class="card-footer">
            <app-pagination [totalCount]="totalCount()" [pageSize]="10" [currentPage]="currentPage()" (pageChange)="onPageChange($event)" />
          </div>
        }
      </div>

      <div class="card mt-3">
        <div class="card-header">
          <h6 class="mb-0"><i class="fa fa-check-circle me-2"></i>{{ '::ValidateCoupon' | abpLocalization }}</h6>
        </div>
        <div class="card-body">
          <div class="row g-2 align-items-end">
            <div class="col-md-4">
              <label class="form-label">{{ '::Code' | abpLocalization }}</label>
              <input type="text" class="form-control form-control-sm" [(ngModel)]="testCouponCode" />
            </div>
            <div class="col-md-4">
              <label class="form-label">{{ '::Customer' | abpLocalization }}</label>
              <select class="form-select form-select-sm" [(ngModel)]="testCustomerId">
                <option value="">{{ '::SelectCustomer' | abpLocalization }}</option>
                @for (c of customers(); track c.id) {
                  <option [value]="c.id">{{ c.name }}</option>
                }
              </select>
            </div>
            <div class="col-md-2">
              <label class="form-label">{{ '::Date' | abpLocalization }}</label>
              <input type="date" class="form-control form-control-sm" [(ngModel)]="testDate" />
            </div>
            <div class="col-md-2">
              <button class="btn btn-primary btn-sm w-100"
                [disabled]="validatingCoupon() || !testCouponCode.trim() || !testCustomerId"
                (click)="validateAndApply()">
                <i class="fa fa-check me-1"></i>{{ '::ApplyCoupon' | abpLocalization }}
              </button>
            </div>
          </div>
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
  private toaster = inject(ToasterService);
  private confirmation = inject(ConfirmationService);

  coupons = signal<CouponCodeDto[]>([]);
  pricingRules = signal<any[]>([]);
  customers = signal<{ id: string; name: string }[]>([]);
  totalCount = signal(0);
  currentPage = signal(1);
  showCreateForm = false;
  newCoupon: any = { couponName: '', couponType: 0, maximumUse: 0, validFrom: '', validUpto: '', pricingRuleId: '', customerId: '' };
  testCouponCode = '';
  testCustomerId = '';
  testDate = new Date().toISOString().split('T')[0];
  validatingCoupon = signal(false);
  appliedPricingRuleId = signal<string | null>(null);

  ngOnInit() {
    this.loadData();
    this.pricingRuleService.getList({ maxResultCount: 200, skipCount: 0, sorting: '' } as any).subscribe({
      next: (res) => this.pricingRules.set((res.items ?? []).filter((r: any) => !r.isDisabled)),
      error: (err: any) => this.toaster.error(err?.error?.error?.data?.detail || err?.error?.error?.message || '::FailedToLoadData'),
    });
    this.customerService.getList({ maxResultCount: 200, skipCount: 0 } as any).subscribe({
      next: (res: any) => this.customers.set((res.items ?? []).filter((c: any) => c.isActive !== false).map((c: any) => ({ id: c.id, name: c.name }))),
      error: (err: any) => this.toaster.error(err?.error?.error?.data?.detail || err?.error?.error?.message || '::FailedToLoadData'),
    });
  }

  onCouponTypeChange(type: number) {
    if (type === 1) {
      this.newCoupon.maximumUse = 1;
    } else {
      this.newCoupon.customerId = '';
    }
  }

  loadData() {
    const skip = (this.currentPage() - 1) * 10;
    this.couponCodeService.getList({ skipCount: skip, maxResultCount: 10, sorting: '' } as any).subscribe({
      next: (res) => {
        this.coupons.set(res.items ?? []);
        this.totalCount.set(res.totalCount ?? 0);
      },
      error: (err: any) => this.toaster.error(err?.error?.error?.data?.detail || err?.error?.error?.message || '::FailedToLoadData'),
    });
  }

  create() {
    const dto: any = {
      couponName: this.newCoupon.couponName,
      couponType: +this.newCoupon.couponType,
      maximumUse: this.newCoupon.couponType === 1 ? 1 : (this.newCoupon.maximumUse || 0),
      pricingRuleId: this.newCoupon.pricingRuleId || undefined,
      customerId: this.newCoupon.couponType === 1 ? (this.newCoupon.customerId || undefined) : undefined,
      validFrom: this.newCoupon.validFrom || undefined,
      validUpto: this.newCoupon.validUpto || undefined,
    };
    this.couponCodeService.create(dto as any).subscribe({
      next: () => {
        this.toaster.success('::SuccessfullyCreated');
        this.showCreateForm = false;
        this.newCoupon = { couponName: '', couponType: 0, maximumUse: 0, validFrom: '', validUpto: '', pricingRuleId: '', customerId: '' };
        this.loadData();
      },
      error: (err: any) => this.toaster.error(err?.error?.error?.data?.detail ?? err?.error?.error?.message ?? '::OperationFailed')
    });
  }

  toggle(coupon: CouponCodeDto) {
    this.couponCodeService.toggle(coupon.id).subscribe({
      next: () => { this.toaster.success(coupon.isEnabled ? '::Disabled' : '::Enabled'); this.loadData(); },
      error: (err: any) => this.toaster.error(err?.error?.error?.data?.detail ?? err?.error?.error?.message ?? '::OperationFailed')
    });
  }

  reverseUsage(coupon: CouponCodeDto) {
    if (!coupon.id) return;
    this.couponCodeService.reverseUsage(coupon.id).subscribe({
      next: () => {
        this.toaster.success('::SuccessfullyUpdated');
        this.loadData();
      },
      error: (err: any) => this.toaster.error(err?.error?.error?.message ?? '::OperationFailed'),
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
        this.toaster.error(err?.error?.error?.data?.detail ?? err?.error?.error?.message ?? '::OperationFailed');
      },
    });
  }

  remove(coupon: CouponCodeDto) {
    this.confirmation.warn('::DeleteConfirmation', '::AreYouSure').subscribe(status => {
      if (status !== Confirmation.Status.confirm) return;
      this.couponCodeService.delete(coupon.id).subscribe({
        next: () => { this.toaster.success('::SuccessfullyDeleted'); this.loadData(); },
        error: (err: any) => this.toaster.error(err?.error?.error?.data?.detail ?? err?.error?.error?.message ?? '::OperationFailed')
      });
    });
  }

  onPageChange(event: any) {
    this.currentPage.set(event.pageIndex);
    this.loadData();
  }
}
