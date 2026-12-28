import { Component, inject, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ItemAttributeService } from '../../proxy/inventory/item-attribute.service';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-item-attribute-list',
  standalone: true,
  imports: [CommonModule, FormsModule, PageModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::ItemAttributes' | abpLocalization">
      <!-- Inline Create Form -->
      <div class="card mb-3"><div class="card-body">
        <h6 class="card-title">{{ '::CreateAttribute' | abpLocalization }}</h6>
        <div class="row g-2 align-items-end">
          <div class="col-md-3">
            <label class="form-label">{{ '::Name' | abpLocalization }}</label>
            <input type="text" class="form-control form-control-sm" [(ngModel)]="newName" [placeholder]="'::Placeholder:AttributeName' | abpLocalization">
          </div>
          <div class="col-md-2">
            <div class="form-check mt-4">
              <input type="checkbox" class="form-check-input" id="isNumeric" [(ngModel)]="isNumeric">
              <label class="form-check-label" for="isNumeric">{{ '::Numeric' | abpLocalization }}</label>
            </div>
          </div>
          @if (isNumeric) {
            <div class="col-md-2">
              <label class="form-label">{{ '::From' | abpLocalization }}</label>
              <input type="number" class="form-control form-control-sm" [(ngModel)]="fromRange">
            </div>
            <div class="col-md-2">
              <label class="form-label">To</label>
              <input type="number" class="form-control form-control-sm" [(ngModel)]="toRange">
            </div>
            <div class="col-md-1">
              <label class="form-label">{{ '::Step' | abpLocalization }}</label>
              <input type="number" class="form-control form-control-sm" [(ngModel)]="increment">
            </div>
          }
          <div class="col-md-2">
            <button class="btn btn-primary btn-sm" (click)="createAttribute()" [disabled]="!newName.trim()">
              <i class="fa fa-plus me-1"></i>{{ '::Create' | abpLocalization }}
            </button>
          </div>
        </div>
      </div></div>

      @if (isLoading) {
        <div class="text-center py-5"><i class="fa fa-spinner fa-spin fa-2x"></i></div>
      }
      @if (!isLoading && attributes.length === 0) {
        <div class="text-center py-5">
          <i class="fa fa-palette fa-3x text-muted mb-3 d-block"></i>
          <p class="text-muted">No item attributes configured yet. Create one to enable variant items.</p>
        </div>
      } @else if (!isLoading) {
        @for (attr of attributes; track attr.id) {
          <div class="card mb-2"><div class="card-body py-2">
            <div class="d-flex justify-content-between align-items-center">
              <div>
                <strong>{{ attr.name }}</strong>
                @if (attr.isNumeric) {
                  <span class="badge bg-info ms-2">Numeric: {{ attr.fromRange }}–{{ attr.toRange }} (step {{ attr.increment }})</span>
                } @else {
                  <span class="badge bg-light text-dark ms-2">{{ attr.values?.length ?? 0 }} values</span>
                }
              </div>
              <button class="btn btn-sm btn-outline-danger" (click)="deleteAttribute(attr.id)">
                <i class="fa fa-trash"></i>
              </button>
            </div>
            @if (!attr.isNumeric) {
              <div class="mt-2 d-flex gap-1 flex-wrap align-items-center">
                @for (v of attr.values; track v.value) {
                  <span class="badge bg-secondary">{{ v.value }} ({{ v.abbreviation }})</span>
                }
                <div class="d-inline-flex gap-1 ms-2">
                  <input type="text" class="form-control form-control-sm" style="width:80px" [placeholder]="'::Placeholder:Value' | abpLocalization" #valInput>
                  <input type="text" class="form-control form-control-sm" style="width:50px" [placeholder]="'::Placeholder:Abbreviation' | abpLocalization" #abbrInput>
                  <button class="btn btn-sm btn-outline-primary" (click)="addValue(attr.id, valInput, abbrInput)">+</button>
                </div>
              </div>
            }
          </div></div>
        }
      }
    </abp-page>
  `
})
export class ItemAttributeListComponent implements OnInit {
  private service = inject(ItemAttributeService);
  private toaster = inject(ToasterService);
  private confirmation = inject(ConfirmationService);

  attributes: any[] = [];
  isLoading = false;

  newName = '';
  isNumeric = false;
  fromRange = 0;
  toRange = 100;
  increment = 1;

  ngOnInit() { this.loadData(); }

  loadData() {
    this.isLoading = true;
    this.service.getList().subscribe({
      next: res => { this.attributes = res ?? []; this.isLoading = false; },
      error: (err: any) => { this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')); this.isLoading = false; }
    });
  }

  createAttribute() {
    const trimmedName = this.newName.trim();
    if (!trimmedName) {
      this.toaster.error('::RequiredField');
      return;
    }

    if (this.isNumeric && (this.fromRange >= this.toRange || this.increment <= 0)) {
      this.toaster.error('::ValidationFailed');
      return;
    }

    const dto: any = {
      name: trimmedName,
      isNumeric: this.isNumeric,
      values: []
    };
    if (this.isNumeric) {
      dto.fromRange = this.fromRange;
      dto.toRange = this.toRange;
      dto.increment = this.increment;
    }
    this.service.create(dto).subscribe({
      next: () => {
        this.toaster.success('::SuccessfullyCreated');
        this.newName = '';
        this.isNumeric = false;
        this.loadData();
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  addValue(attrId: string, valInput: HTMLInputElement, abbrInput: HTMLInputElement) {
    const val = valInput.value.trim();
    const abbr = abbrInput.value.trim();
    if (!val || !abbr) return;

    this.service.addValue(attrId, { value: val, abbreviation: abbr } as any).subscribe({
      next: () => {
        valInput.value = '';
        abbrInput.value = '';
        this.loadData();
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  deleteAttribute(id: string) {
    this.confirmation.warn('::DeleteConfirmation', '::AreYouSure').subscribe(status => {
      if (status !== Confirmation.Status.confirm) return;
      this.service.delete(id).subscribe({
        next: () => {
          this.toaster.success('::SuccessfullyDeleted');
          this.loadData();
        },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
    });
  }
}
