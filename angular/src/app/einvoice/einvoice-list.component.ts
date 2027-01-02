import { isAwaitingLhdnValidation } from '../shared/utils/lhdn-submission.util';
import { Component, inject, OnInit, signal, computed, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe, LocalizationService, PermissionService } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { EInvoiceService } from '../proxy/einvoice/einvoice.service';
import { PaginationComponent, type PageEvent } from '../shared/components/pagination/pagination.component';
import { CompanyContextService } from '../shared/services/company-context.service';
import { LhdnStatusBadgeComponent } from '../shared/components/lhdn-status-badge/lhdn-status-badge.component';
import type { EInvoiceSubmissionDto, LhdnNotificationDto, LhdnRecentDocumentDto, LhdnValidationStepDto } from '../proxy/einvoice/models';
import { extractAbpErrorMessage } from '../shared/utils/abp-error.util';

@Component({
  selector: 'app-einvoice-list',
  standalone: true,
  imports: [CommonModule, FormsModule, RouterLink, PageModule, LocalizationPipe, PaginationComponent, LhdnStatusBadgeComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::EInvoiceSubmissions' | abpLocalization">
      <!-- Summary strip -->
      <div class="row g-3 mb-4">
        <div class="col-6 col-md">
          <div class="card border-0 bg-body-tertiary text-center p-3">
            <div class="fs-2 fw-bold text-info">{{ awaitingCount() }}</div>
            <div class="small text-muted">{{ '::AwaitingValidation' | abpLocalization }}</div>
          </div>
        </div>
        <div class="col-6 col-md order-first">
          <div class="card border-0 bg-body-tertiary text-center p-3">
            <div class="fs-2 fw-bold text-primary">{{ scopedTotalCount() }}</div>
            <div class="small text-muted">{{ '::Total' | abpLocalization }}</div>
          </div>
        </div>
        <div class="col-6 col-md">
          <div class="card border-0 bg-body-tertiary text-center p-3">
            <div class="fs-2 fw-bold text-success">{{ validCount() }}</div>
            <div class="small text-muted">{{ '::Valid' | abpLocalization }}</div>
          </div>
        </div>
        <div class="col-6 col-md">
          <div class="card border-0 bg-body-tertiary text-center p-3">
            <div class="fs-2 fw-bold text-danger">{{ invalidCount() }}</div>
            <div class="small text-muted">{{ '::Invalid' | abpLocalization }}</div>
          </div>
        </div>
        <div class="col-6 col-md">
          <div class="card border-0 bg-body-tertiary text-center p-3">
            <div class="fs-2 fw-bold text-secondary">{{ cancelledCount() }}</div>
            <div class="small text-muted">{{ '::Cancelled' | abpLocalization }}</div>
          </div>
        </div>
      </div>

      <div class="card">
        <div class="card-header d-flex justify-content-between align-items-center flex-wrap gap-2">
          <ul class="nav nav-tabs card-header-tabs">
            <li class="nav-item">
              <button type="button" class="nav-link" [class.active]="activeTab() === 'local'" (click)="switchTab('local')">
                {{ '::LocalSubmissions' | abpLocalization }}
              </button>
            </li>
            <li class="nav-item">
              <button type="button" class="nav-link" [class.active]="activeTab() === 'portal'" (click)="switchTab('portal')">
                <i class="fa fa-cloud-download-alt me-1"></i>{{ '::LhdnPortalDocuments' | abpLocalization }}
              </button>
            </li>
            <li class="nav-item">
              <button type="button" class="nav-link" [class.active]="activeTab() === 'notifications'" (click)="switchTab('notifications')">
                <i class="fa fa-bell me-1"></i>{{ '::LhdnNotifications' | abpLocalization }}
              </button>
            </li>
          </ul>
          <div class="d-flex gap-2">
            <a class="btn btn-outline-secondary btn-sm" routerLink="/einvoice/settings">
              <i class="fa fa-cog me-1"></i>{{ '::Settings' | abpLocalization }}
            </a>
            <a class="btn btn-primary btn-sm" routerLink="/einvoice/batch-submit">
              <i class="fa fa-paper-plane me-1"></i>{{ '::BatchSubmit' | abpLocalization }}
            </a>
          </div>
        </div>

        @if (activeTab() === 'portal') {
          <div class="card-body border-bottom py-2">
            <div class="d-flex gap-2 flex-wrap align-items-center justify-content-between">
              <div class="d-flex gap-2 flex-wrap align-items-center">
                <label class="small text-muted mb-0">{{ '::Direction' | abpLocalization }}:</label>
                <select class="form-select form-select-sm" style="width: auto"
                  [ngModel]="portalDirection()" (ngModelChange)="portalDirection.set($event); loadPortalDocuments()">
                  <option value="">{{ '::All' | abpLocalization }}</option>
                  <option value="Received">{{ '::Received' | abpLocalization }}</option>
                  <option value="Sent">{{ '::Sent' | abpLocalization }}</option>
                </select>
                <select class="form-select form-select-sm" style="width: auto"
                  [ngModel]="portalDocumentType()" (ngModelChange)="portalDocumentType.set($event); loadPortalDocuments()">
                  <option value="">{{ '::LhdnDocType' | abpLocalization }}: {{ '::All' | abpLocalization }}</option>
                  <option value="01">01 Invoice</option>
                  <option value="02">02 Credit Note</option>
                  <option value="03">03 Debit Note</option>
                  <option value="04">04 Refund Note</option>
                  <option value="11">11 Self-Billed Invoice</option>
                  <option value="12">12 Self-Billed CN</option>
                  <option value="13">13 Self-Billed DN</option>
                  <option value="14">14 Self-Billed Refund</option>
                </select>
                <input type="date" class="form-control form-control-sm" style="width: auto"
                  [ngModel]="portalFromDate()" (ngModelChange)="portalFromDate.set($event)"
                  [title]="'::FromDate' | abpLocalization" />
                <input type="date" class="form-control form-control-sm" style="width: auto"
                  [ngModel]="portalToDate()" (ngModelChange)="portalToDate.set($event)"
                  [title]="'::ToDate' | abpLocalization" />
                <input type="search" class="form-control form-control-sm" style="width: 190px"
                  [ngModel]="portalUuidFilter()" (ngModelChange)="portalUuidFilter.set($event)"
                  (keyup.enter)="loadPortalDocuments()" placeholder="UUID..." />
              </div>
              <button type="button" class="btn btn-outline-primary btn-sm" (click)="loadPortalDocuments()" [disabled]="portalLoading()">
                <i class="fa fa-refresh me-1" [class.fa-spin]="portalLoading()"></i>{{ '::FetchFromLhdn' | abpLocalization }}
              </button>
            </div>
          </div>
          <div class="card-body p-0">
            @if (portalLoading()) {
              <div class="text-center py-5"><i class="fa fa-spinner fa-spin fa-2x text-muted"></i></div>
            } @else if (portalDocs().length === 0) {
              <div class="text-center py-5">
                <i class="fa fa-cloud fa-3x text-muted mb-3 d-block"></i>
                <p class="text-muted">{{ '::NoRecentLhdnDocuments' | abpLocalization }}</p>
              </div>
            } @else {
              <div class="table-responsive">
                <table class="table table-hover mb-0">
                  <thead class="table-light"><tr>
                    <th>{{ '::Document' | abpLocalization }}</th>
                    <th>{{ '::Direction' | abpLocalization }}</th>
                    <th>{{ '::Issuer' | abpLocalization }}</th>
                    <th>{{ '::Receiver' | abpLocalization }}</th>
                    <th class="text-end">{{ '::Total' | abpLocalization }}</th>
                    <th>{{ '::Status' | abpLocalization }}</th>
                    <th>{{ '::Qr' | abpLocalization }}</th>
                    <th></th>
                  </tr></thead>
                  <tbody>
                    @for (doc of portalDocs(); track doc.uuid) {
                      <tr>
                        <td class="small">
                          <div class="fw-semibold">{{ doc.internalId || '—' }}</div>
                          <div class="font-monospace text-muted">{{ (doc.uuid ?? '') | slice:0:16 }}{{ doc.uuid ? '…' : '' }}</div>
                        </td>
                        <td>
                          <span class="badge" [class]="doc.direction === 'Received' ? 'bg-info text-dark' : 'bg-secondary'">
                            {{ doc.direction || '—' }}
                          </span>
                        </td>
                        <td class="small">{{ doc.issuerName || '—' }}<br><span class="text-muted">{{ doc.issuerTin || '' }}</span></td>
                        <td class="small">{{ doc.receiverName || '—' }}<br><span class="text-muted">{{ doc.receiverId || '' }}</span></td>
                        <td class="text-end small font-monospace">{{ (doc.totalPayableAmount ?? 0) | number:'1.2-2' }}</td>
                        <td><app-lhdn-status-badge [status]="doc.status || 'Unknown'" /></td>
                        <td>
                          @if (doc.qrCodeUrl) {
                            <a [href]="doc.qrCodeUrl" target="_blank" rel="noopener noreferrer" class="btn btn-outline-secondary btn-sm">
                              <i class="fa fa-qrcode"></i>
                            </a>
                          } @else { <span class="text-muted">—</span> }
                        </td>
                        <td>
                          <div class="btn-group btn-group-sm">
                            @if (doc.uuid) {
                              <button type="button" class="btn btn-outline-secondary"
                                [disabled]="loadingRawUuid() === doc.uuid"
                                [title]="'::ViewRawDocument' | abpLocalization"
                                (click)="viewRawDocument(doc)">
                                <i class="fa" [class]="loadingRawUuid() === doc.uuid ? 'fa-spinner fa-spin' : 'fa-code'"></i>
                              </button>
                            }
                            @if (canCancelEInvoice() && doc.direction === 'Received' && doc.status === 'Valid' && doc.uuid) {
                              <button type="button" class="btn btn-outline-warning"
                                [disabled]="isPortalRejectionWindowExpired(doc)"
                                [title]="(isPortalRejectionWindowExpired(doc) ? '::CancellationNotAllowedAfter72Hours' : '::RejectEInvoice') | abpLocalization"
                                (click)="openPortalRejectModal(doc)">
                                <i class="fa fa-ban"></i>
                              </button>
                            }
                          </div>
                        </td>
                      </tr>
                    }
                  </tbody>
                </table>
              </div>
            }
          </div>
        } @else if (activeTab() === 'notifications') {
          <div class="card-body border-bottom py-2">
            <div class="d-flex gap-2 flex-wrap align-items-center justify-content-between">
              <div class="d-flex gap-2 flex-wrap align-items-center">
                <select class="form-select form-select-sm" style="width: auto"
                  [ngModel]="notifType()" (ngModelChange)="notifType.set($event); loadNotifications()">
                  <option value="">{{ '::AllTypes' | abpLocalization }}</option>
                  <option value="3">Document Validated</option>
                  <option value="6">Document Cancelled</option>
                  <option value="7">Document Rejected</option>
                  <option value="10">Document Received</option>
                </select>
                <select class="form-select form-select-sm" style="width: auto"
                  [ngModel]="notifStatus()" (ngModelChange)="notifStatus.set($event); loadNotifications()">
                  <option value="">{{ '::Status' | abpLocalization }}: {{ '::All' | abpLocalization }}</option>
                  <option value="delivered">{{ '::Delivered' | abpLocalization }}</option>
                  <option value="pending">{{ '::Pending' | abpLocalization }}</option>
                  <option value="error">Error</option>
                </select>
                <input type="date" class="form-control form-control-sm" style="width: auto"
                  [ngModel]="notifFromDate()" (ngModelChange)="notifFromDate.set($event)"
                  [title]="'::FromDate' | abpLocalization" />
                <input type="date" class="form-control form-control-sm" style="width: auto"
                  [ngModel]="notifToDate()" (ngModelChange)="notifToDate.set($event)"
                  [title]="'::ToDate' | abpLocalization" />
              </div>
              <button type="button" class="btn btn-outline-primary btn-sm" (click)="loadNotifications()" [disabled]="notifLoading()">
                <i class="fa fa-refresh me-1" [class.fa-spin]="notifLoading()"></i>{{ '::FetchNotifications' | abpLocalization }}
              </button>
            </div>
          </div>
          <div class="card-body p-0">
            @if (notifLoading()) {
              <div class="text-center py-5"><i class="fa fa-spinner fa-spin fa-2x text-muted"></i></div>
            } @else if (notifications().length === 0) {
              <div class="text-center py-5">
                <i class="fa fa-bell-slash fa-3x text-muted mb-3 d-block"></i>
                <p class="text-muted">{{ '::NoLhdnNotifications' | abpLocalization }}</p>
              </div>
            } @else {
              <div class="table-responsive">
                <table class="table table-hover mb-0">
                  <thead class="table-light"><tr>
                    <th>{{ '::Type' | abpLocalization }}</th>
                    <th>{{ '::Subject' | abpLocalization }}</th>
                    <th>{{ '::Message' | abpLocalization }}</th>
                    <th>{{ '::Status' | abpLocalization }}</th>
                    <th>{{ '::Date' | abpLocalization }}</th>
                  </tr></thead>
                  <tbody>
                    @for (n of notifications(); track n.notificationId || $index) {
                      <tr>
                        <td class="small fw-semibold">{{ n.typeName || n.typeId || '—' }}</td>
                        <td class="small">{{ n.notificationSubject || '—' }}</td>
                        <td class="small text-muted">{{ n.finalMessage || n.address || '—' }}</td>
                        <td>
                          <span class="badge"
                            [class]="(n.status || '').toLowerCase() === 'delivered' ? 'bg-success' : ((n.status || '').toLowerCase() === 'error' ? 'bg-danger' : 'bg-secondary')">
                            {{ n.status || '—' }}
                          </span>
                        </td>
                        <td class="small text-muted">{{ (n.deliveredDateTime || n.receivedDateTime || n.creationDateTime) | date:'dd/MM/yyyy HH:mm' }}</td>
                      </tr>
                    }
                  </tbody>
                </table>
              </div>
            }
          </div>
        } @else {
        <!-- Filter bar -->
        <div class="card-body border-bottom py-2">
          <div class="d-flex gap-2 flex-wrap align-items-center justify-content-between">
            <div class="d-flex gap-2 flex-wrap align-items-center">
              <label class="small text-muted mb-0">{{ '::FilterByStatus' | abpLocalization }}:</label>
              @for (s of statuses; track s) {
                <button class="btn btn-sm"
                  [class.btn-secondary]="filterStatus() !== s"
                  [class.btn-primary]="filterStatus() === s"
                  (click)="setFilter(s)">
                  {{ (s ? '::' + s : '::All') | abpLocalization }}
                </button>
              }
            </div>
            <div class="input-group input-group-sm" style="max-width: 280px">
              <input type="text" class="form-control"
                [ngModel]="searchTerm()"
                (ngModelChange)="searchTerm.set($event)"
                (keyup.enter)="onSearch()"
                [placeholder]="'::SearchSubmissionsPlaceholder' | abpLocalization" />
              <button class="btn btn-outline-secondary" type="button" (click)="onSearch()">
                <i class="fa fa-search"></i>
              </button>
            </div>
          </div>
        </div>

        <div class="card-body p-0">
          @if (isLoading()) {
            <div class="text-center py-5"><i class="fa fa-spinner fa-spin fa-2x text-muted"></i></div>
          } @else if (filtered().length === 0) {
            <div class="text-center py-5">
              <i class="fa fa-file-invoice fa-3x text-muted mb-3 d-block"></i>
              <p class="text-muted">{{ '::NoEInvoiceSubmissionsFound' | abpLocalization }}</p>
            </div>
          } @else {
            <table class="table table-hover mb-0">
              <thead class="table-light"><tr>
                <th>{{ '::Document' | abpLocalization }}</th>
                <th>{{ '::Type' | abpLocalization }}</th>
                <th>{{ '::Submitted' | abpLocalization }}</th>
                <th>{{ '::Uuid' | abpLocalization }}</th>
                <th>{{ '::Status' | abpLocalization }}</th>
                <th>{{ '::Qr' | abpLocalization }}</th>
                <th></th>
              </tr></thead>
              <tbody>
                @for (inv of filtered(); track inv.id) {
                  <tr>
                    <td class="fw-semibold small">{{ inv.sourceDocumentType }}<br>
                      @if (getSourceDocumentRoute(inv); as route) {
                        <a [routerLink]="route" class="text-decoration-none">{{ inv.sourceDocumentNumber || inv.sourceDocumentId }}</a>
                      } @else {
                        <span class="text-muted">{{ inv.sourceDocumentNumber || inv.sourceDocumentId }}</span>
                      }
                    </td>
                    <td><span class="badge bg-info text-dark">{{ inv.documentTypeCode || '01' }}</span></td>
                    <td class="small">{{ inv.submittedAt ? (inv.submittedAt | date:'dd/MM/yyyy HH:mm') : '—' }}</td>
                    <td class="font-monospace small text-muted" style="max-width:140px;overflow:hidden;text-overflow:ellipsis"
                      [title]="inv.documentUuid ?? ''">
                      {{ (inv.documentUuid ?? '') | slice:0:16 }}{{ inv.documentUuid ? '…' : '' }}
                    </td>
                    <td>
                      <app-lhdn-status-badge [status]="inv.status || 'NotSubmitted'" />
                      @if (inv.reason && inv.status !== 'Valid') {
                        <div class="small text-muted text-truncate" style="max-width:260px" [title]="inv.reason">{{ inv.reason }}</div>
                      }
                    </td>
                    <td>
                      @if (inv.qrCodeUrl) {
                        <a [href]="inv.qrCodeUrl" target="_blank" rel="noopener noreferrer" class="btn btn-outline-secondary btn-sm"
                          [title]="'::VerifyOnLhdn' | abpLocalization">
                          <i class="fa fa-qrcode"></i>
                        </a>
                      } @else { <span class="text-muted">—</span> }
                    </td>
                    <td>
                      <div class="btn-group btn-group-sm">
                        <button class="btn btn-outline-secondary" [title]="'::ViewDetails' | abpLocalization" (click)="openDetailModal(inv)">
                          <i class="fa fa-eye"></i>
                        </button>
                        <button class="btn btn-outline-primary" [disabled]="refreshingId() === inv.id" [title]="'::RefreshStatus' | abpLocalization" (click)="refreshStatus(inv)">
                          <i class="fa fa-refresh" [class.fa-spin]="refreshingId() === inv.id"></i>
                        </button>
                        @if (canCancelEInvoice() && inv.sourceDocumentType === 'PurchaseInvoice' && (inv.status === 'Valid' || isAwaiting(inv.status))) {
                          <button
                            class="btn btn-outline-warning"
                            [disabled]="isCancellationWindowExpired(inv)"
                            [title]="(isCancellationWindowExpired(inv) ? '::CancellationNotAllowedAfter72Hours' : '::RejectEInvoice') | abpLocalization"
                            (click)="openRejectModal(inv)">
                            <i class="fa fa-ban"></i>
                          </button>
                        }
                        @if (canCancelEInvoice() && (inv.status === 'Valid' || isAwaiting(inv.status))) {
                          <button
                            class="btn btn-outline-danger"
                            [disabled]="isCancellationWindowExpired(inv)"
                            [title]="(isCancellationWindowExpired(inv) ? '::CancellationNotAllowedAfter72Hours' : '::CancelEInvoice') | abpLocalization"
                            (click)="openCancelModal(inv)">
                            <i class="fa fa-times"></i>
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
        }
      </div>
      @if (activeTab() === 'local') {
        <app-pagination [totalCount]="totalCount()" [pageSize]="pageSize"
          [currentPage]="currentPage" (pageChange)="onPageChange($event)" />
      }

      @if (cancelTarget(); as target) {
        <div class="modal d-block" tabindex="-1" style="background: rgba(0,0,0,0.45)">
          <div class="modal-dialog modal-dialog-centered">
            <div class="modal-content">
              <div class="modal-header py-2">
                <h6 class="modal-title text-danger">
                  <i class="fa fa-triangle-exclamation me-1"></i>{{ '::CancelEInvoice' | abpLocalization }}
                </h6>
                <button type="button" class="btn-close" (click)="closeCancelModal()" [disabled]="isCancelling()"></button>
              </div>
              <div class="modal-body">
                <div class="alert alert-warning small py-2 mb-3">
                  {{ '::CancelEInvoiceWarning' | abpLocalization }}
                </div>
                <div class="small text-muted mb-2">
                  <strong>{{ target.sourceDocumentType }}</strong> · {{ target.documentUuid || target.sourceDocumentId }}
                </div>
                <label class="form-label small fw-semibold">{{ '::CancelReason' | abpLocalization }} *</label>
                <div class="d-flex flex-wrap gap-1 mb-2">
                  @for (preset of cancelPresets; track preset) {
                    <button type="button" class="btn btn-outline-secondary btn-sm py-0 px-2" (click)="cancelReason.set(preset)">
                      {{ preset }}
                    </button>
                  }
                </div>
                <textarea
                  class="form-control form-control-sm"
                  rows="3"
                  maxlength="300"
                  [ngModel]="cancelReason()"
                  (ngModelChange)="cancelReason.set($event)"
                  [placeholder]="'::LhdnCancelReasonPlaceholder' | abpLocalization"></textarea>
                <div class="d-flex justify-content-end small mt-1" [class.text-danger]="cancelReason().trim().length > 300" [class.text-muted]="cancelReason().trim().length <= 300">
                  {{ cancelReason().trim().length }}/300
                </div>
              </div>
              <div class="modal-footer py-2">
                <button type="button" class="btn btn-sm btn-secondary" (click)="closeCancelModal()" [disabled]="isCancelling()">
                  {{ '::Close' | abpLocalization }}
                </button>
                <button type="button" class="btn btn-sm btn-danger" (click)="confirmCancel()" [disabled]="!cancelReason().trim() || cancelReason().trim().length > 300 || isCancelling()">
                  @if (isCancelling()) { <span class="spinner-border spinner-border-sm me-1"></span> }
                  {{ '::ConfirmCancel' | abpLocalization }}
                </button>
              </div>
            </div>
          </div>
        </div>
      }

      @if (rejectTarget(); as target) {
        <div class="modal d-block" tabindex="-1" style="background: rgba(0,0,0,0.45)">
          <div class="modal-dialog modal-dialog-centered">
            <div class="modal-content">
              <div class="modal-header py-2">
                <h6 class="modal-title text-warning">
                  <i class="fa fa-ban me-1"></i>{{ '::RejectEInvoice' | abpLocalization }}
                </h6>
                <button type="button" class="btn-close" (click)="closeRejectModal()" [disabled]="isRejecting()"></button>
              </div>
              <div class="modal-body">
                <div class="alert alert-warning small py-2 mb-3">
                  {{ '::RejectEInvoiceWarning' | abpLocalization }}
                </div>
                <div class="small text-muted mb-2">
                  <strong>{{ target.sourceDocumentType }}</strong> · {{ target.sourceDocumentNumber || target.documentUuid || target.sourceDocumentId }}
                </div>
                <label class="form-label small fw-semibold">{{ '::RejectReason' | abpLocalization }} *</label>
                <textarea
                  class="form-control form-control-sm"
                  rows="3"
                  maxlength="300"
                  [ngModel]="rejectReason()"
                  (ngModelChange)="rejectReason.set($event)"
                  [placeholder]="'::LhdnCancelReasonPlaceholder' | abpLocalization"></textarea>
                <div class="d-flex justify-content-end small mt-1" [class.text-danger]="rejectReason().trim().length > 300" [class.text-muted]="rejectReason().trim().length <= 300">
                  {{ rejectReason().trim().length }}/300
                </div>
              </div>
              <div class="modal-footer py-2">
                <button type="button" class="btn btn-sm btn-secondary" (click)="closeRejectModal()" [disabled]="isRejecting()">
                  {{ '::Close' | abpLocalization }}
                </button>
                <button type="button" class="btn btn-sm btn-warning" (click)="confirmReject()" [disabled]="!rejectReason().trim() || rejectReason().trim().length > 300 || isRejecting()">
                  @if (isRejecting()) { <span class="spinner-border spinner-border-sm me-1"></span> }
                  {{ '::ConfirmReject' | abpLocalization }}
                </button>
              </div>
            </div>
          </div>
        </div>
      }

      @if (detailTarget(); as detail) {
        <div class="modal d-block" tabindex="-1" style="background: rgba(0,0,0,0.45)">
          <div class="modal-dialog modal-lg modal-dialog-centered modal-dialog-scrollable">
            <div class="modal-content">
              <div class="modal-header py-2">
                <h6 class="modal-title">
                  <i class="fa fa-file-invoice me-1"></i>{{ '::SubmissionDetails' | abpLocalization }}
                </h6>
                <button type="button" class="btn-close" (click)="closeDetailModal()"></button>
              </div>
              <div class="modal-body small">
                <div class="row g-2 mb-3">
                  <div class="col-md-6"><strong>{{ '::Document' | abpLocalization }}:</strong> {{ detail.sourceDocumentType }} · {{ detail.sourceDocumentNumber || detail.sourceDocumentId }}</div>
                  <div class="col-md-3"><strong>{{ '::Type' | abpLocalization }}:</strong> {{ detail.documentTypeCode || '01' }}</div>
                  <div class="col-md-3"><strong>{{ '::Status' | abpLocalization }}:</strong> <app-lhdn-status-badge [status]="detail.status || 'NotSubmitted'" /></div>
                  <div class="col-md-6"><strong>{{ '::SubmissionUid' | abpLocalization }}:</strong> <span class="font-monospace">{{ detail.submissionUid || '—' }}</span></div>
                  <div class="col-md-6"><strong>{{ '::Uuid' | abpLocalization }}:</strong> <span class="font-monospace">{{ detail.documentUuid || '—' }}</span></div>
                  <div class="col-md-6"><strong>{{ '::LongId' | abpLocalization }}:</strong> <span class="font-monospace">{{ detail.longId || '—' }}</span></div>
                  <div class="col-md-6"><strong>{{ '::Submitted' | abpLocalization }}:</strong> {{ detail.submittedAt ? (detail.submittedAt | date:'dd/MM/yyyy HH:mm:ss') : '—' }}</div>
                  @if (detail.validatedAt) {
                    <div class="col-md-6"><strong>{{ '::ValidatedAt' | abpLocalization }}:</strong> {{ detail.validatedAt | date:'dd/MM/yyyy HH:mm:ss' }}</div>
                  }
                  @if (detail.cancelledAt) {
                    <div class="col-md-6"><strong>{{ '::CancelledAt' | abpLocalization }}:</strong> {{ detail.cancelledAt | date:'dd/MM/yyyy HH:mm:ss' }}</div>
                  }
                </div>
                @if (detail.reason) {
                  <div class="alert alert-danger py-2 mb-3">
                    <strong>{{ '::Reason' | abpLocalization }}:</strong> {{ detail.reason }}
                  </div>
                }
                @if (detail.documentUuid) {
                  <div class="mb-3">
                    <div class="d-flex justify-content-between align-items-center mb-2">
                      <label class="form-label fw-semibold mb-0">{{ '::ValidationSteps' | abpLocalization }}</label>
                      <button type="button" class="btn btn-outline-primary btn-sm"
                        [disabled]="loadingDetails()" (click)="loadValidationDetails(detail.documentUuid!)">
                        <i class="fa me-1" [class]="loadingDetails() ? 'fa-spinner fa-spin' : 'fa-list-check'"></i>
                        {{ '::FetchValidationSteps' | abpLocalization }}
                      </button>
                    </div>
                    @if (detailValidationSteps().length > 0) {
                      <div class="table-responsive">
                        <table class="table table-sm table-bordered mb-0">
                          <thead class="table-light"><tr>
                            <th>{{ '::Name' | abpLocalization }}</th>
                            <th>{{ '::Status' | abpLocalization }}</th>
                            <th>{{ '::Reason' | abpLocalization }}</th>
                          </tr></thead>
                          <tbody>
                            @for (step of detailValidationSteps(); track $index) {
                              <tr>
                                <td>{{ step.name || '—' }}</td>
                                <td>
                                  <span class="badge" [class]="step.status === 'Valid' ? 'bg-success' : 'bg-danger'">
                                    {{ step.status || '—' }}
                                  </span>
                                </td>
                                <td class="text-danger">{{ step.errorMessage || '—' }}</td>
                              </tr>
                            }
                          </tbody>
                        </table>
                      </div>
                    }
                  </div>
                }
                @if (detail.rawResponse) {
                  <label class="form-label fw-semibold">{{ '::RawResponse' | abpLocalization }}</label>
                  <pre class="bg-body-tertiary p-2 rounded border mb-0" style="max-height: 260px; overflow: auto; white-space: pre-wrap;">{{ formatRawResponse(detail.rawResponse) }}</pre>
                }
              </div>
              <div class="modal-footer py-2">
                <button type="button" class="btn btn-sm btn-secondary" (click)="closeDetailModal()">
                  {{ '::Close' | abpLocalization }}
                </button>
              </div>
            </div>
          </div>
        </div>
      }
    </abp-page>
  `,
})
export class EInvoiceListComponent implements OnInit {
  private service = inject(EInvoiceService);
  private l = inject(LocalizationService);
  private toaster = inject(ToasterService);
  private companyContext = inject(CompanyContextService, { optional: true });
  private permissionService = inject(PermissionService, { optional: true });

  items = signal<EInvoiceSubmissionDto[]>([]);
  totalCount = signal(0);
  isLoading = signal(false);
  activeTab = signal<'local' | 'portal' | 'notifications'>('local');
  portalDocs = signal<LhdnRecentDocumentDto[]>([]);
  portalLoading = signal(false);
  portalDirection = signal<string>('Received');
  portalDocumentType = signal<string>('');
  portalFromDate = signal<string>('');
  portalToDate = signal<string>('');
  portalUuidFilter = signal<string>('');
  notifications = signal<LhdnNotificationDto[]>([]);
  notifLoading = signal(false);
  notifType = signal<string>('');
  notifStatus = signal<string>('');
  notifFromDate = signal<string>('');
  notifToDate = signal<string>('');
  loadingRawUuid = signal<string | null>(null);
  rejectPortalUuid = signal<string | null>(null);
  filterStatus = signal('');
  searchTerm = signal('');
  cancelTarget = signal<EInvoiceSubmissionDto | null>(null);
  cancelReason = signal('');
  isCancelling = signal(false);
  rejectTarget = signal<EInvoiceSubmissionDto | null>(null);
  rejectReason = signal('');
  isRejecting = signal(false);
  detailTarget = signal<EInvoiceSubmissionDto | null>(null);
  detailValidationSteps = signal<LhdnValidationStepDto[]>([]);
  loadingDetails = signal(false);
  refreshingId = signal<string | null>(null);
  currentPage = 0;
  pageSize = 50;

  readonly awaitingFilter = 'AwaitingValidation';
  readonly isAwaiting = isAwaitingLhdnValidation;
  statuses = ['', this.awaitingFilter, 'Valid', 'Invalid', 'Rejected', 'Failed', 'Cancelled'];
  cancelPresets = ['Wrong buyer details', 'Incorrect invoice amount', 'Duplicate submission', 'Order cancelled'];

  companyItems = computed(() => {
    const cid = this.companyContext?.currentCompanyId?.();
    if (!cid) return this.items();
    return this.items().filter(i => !i.companyId || i.companyId === cid);
  });

  filtered = computed(() => {
    const s = this.filterStatus();
    if (!s) return this.companyItems();
    if (s === this.awaitingFilter) return this.companyItems().filter(i => isAwaitingLhdnValidation(i.status));
    return this.companyItems().filter(i => i.status === s);
  });

  scopedTotalCount = computed(() => {
    const cid = this.companyContext?.currentCompanyId?.();
    return cid ? this.companyItems().length : this.totalCount();
  });

  awaitingCount = computed(() => this.companyItems().filter(i => isAwaitingLhdnValidation(i.status)).length);
  validCount = computed(() => this.companyItems().filter(i => i.status === 'Valid').length);
  invalidCount = computed(() => this.companyItems().filter(i => i.status === 'Invalid' || i.status === 'Rejected' || i.status === 'Failed').length);
  cancelledCount = computed(() => this.companyItems().filter(i => i.status === 'Cancelled').length);

  canCancelEInvoice(): boolean {
    return this.permissionService?.getGrantedPolicy?.('MyERP.EInvoice.Cancel') ?? true;
  }

  getSourceDocumentRoute(inv: EInvoiceSubmissionDto): string[] | null {
    if (!inv.sourceDocumentId) return null;
    if (inv.sourceDocumentType === 'SalesInvoice') return ['/sales/invoices', inv.sourceDocumentId];
    if (inv.sourceDocumentType === 'PurchaseInvoice') return ['/purchasing/invoices', inv.sourceDocumentId];
    return null;
  }

  ngOnInit(): void {
    this.companyContext?.load?.();
    this.loadData();
  }

  loadData(): void {
    this.isLoading.set(true);
    const companyId = this.companyContext?.currentCompanyId?.() || undefined;
    const status = this.filterStatus() || undefined;
    const filter = this.searchTerm().trim() || undefined;
    this.service.getList({
      companyId,
      status,
      filter,
      skipCount: this.currentPage * this.pageSize,
      maxResultCount: this.pageSize,
    }).subscribe({
      next: r => { this.items.set(r.items ?? []); this.totalCount.set(r.totalCount); this.isLoading.set(false); },
      error: (err: any) => {
        this.isLoading.set(false);
        this.toaster.error(extractAbpErrorMessage(err, this.l.instant('::FailedToLoadEInvoices')));
      },
    });
  }

  setFilter(status: string): void {
    this.filterStatus.set(status);
    this.currentPage = 0;
    this.loadData();
  }

  onSearch(): void {
    this.currentPage = 0;
    this.loadData();
  }

  openDetailModal(inv: EInvoiceSubmissionDto): void {
    this.detailValidationSteps.set([]);
    this.detailTarget.set(inv);
  }

  closeDetailModal(): void {
    this.detailTarget.set(null);
    this.detailValidationSteps.set([]);
  }

  loadValidationDetails(documentUuid: string): void {
    if (!documentUuid || this.loadingDetails() || typeof this.service.getDocumentDetails !== 'function') return;
    this.loadingDetails.set(true);
    this.service.getDocumentDetails(documentUuid).subscribe({
      next: res => {
        this.loadingDetails.set(false);
        if (res.isSuccess === false) {
          this.toaster.error(res.errorMessage || this.l.instant('::OperationFailed'));
          return;
        }
        this.detailValidationSteps.set(res.validationSteps ?? []);
        const current = this.detailTarget();
        if (current) {
          this.detailTarget.set({
            ...current,
            status: res.status ?? current.status,
            longId: res.longId ?? current.longId,
            qrCodeUrl: res.qrCodeUrl ?? current.qrCodeUrl,
            reason: res.documentStatusReason ?? current.reason,
          });
        }
      },
      error: (err: any) => {
        this.loadingDetails.set(false);
        this.toaster.error(extractAbpErrorMessage(err, this.l.instant('::OperationFailed')));
      },
    });
  }

  formatRawResponse(raw: string): string {
    try {
      return JSON.stringify(JSON.parse(raw), null, 2);
    } catch {
      return raw;
    }
  }

  switchTab(tab: 'local' | 'portal' | 'notifications'): void {
    this.activeTab.set(tab);
    if (tab === 'portal' && this.portalDocs().length === 0) {
      this.loadPortalDocuments();
    } else if (tab === 'notifications' && this.notifications().length === 0) {
      this.loadNotifications();
    }
  }

  loadNotifications(): void {
    if (typeof this.service.getNotifications !== 'function') return;
    this.notifLoading.set(true);
    const fromDate = this.notifFromDate().trim();
    const toDate = this.notifToDate().trim();
    this.service.getNotifications({
      pageNo: 1,
      pageSize: 50,
      type: this.notifType() || undefined,
      status: this.notifStatus() || undefined,
      dateFrom: fromDate ? `${fromDate}T00:00:00Z` : undefined,
      dateTo: toDate ? `${toDate}T23:59:59Z` : undefined,
    }).subscribe({
      next: res => {
        this.notifLoading.set(false);
        if (res.isSuccess === false) {
          this.toaster.error(res.errorMessage || this.l.instant('::OperationFailed'));
          this.notifications.set([]);
          return;
        }
        this.notifications.set(res.notifications ?? []);
      },
      error: (err: any) => {
        this.notifLoading.set(false);
        this.toaster.error(extractAbpErrorMessage(err, this.l.instant('::OperationFailed')));
      },
    });
  }

  loadPortalDocuments(): void {
    this.portalLoading.set(true);
    const uuid = this.portalUuidFilter().trim();
    const docType = this.portalDocumentType().trim();
    const fromDate = this.portalFromDate().trim();
    const toDate = this.portalToDate().trim();
    const useSearchApi = !!(uuid || docType || fromDate || toDate) && typeof this.service.searchDocuments === 'function';

    const req$ = useSearchApi
      ? this.service.searchDocuments({
          pageNo: 1,
          pageSize: 50,
          direction: this.portalDirection() || undefined,
          documentType: docType || undefined,
          uuid: uuid || undefined,
          submissionDateFrom: fromDate ? `${fromDate}T00:00:00Z` : undefined,
          submissionDateTo: toDate ? `${toDate}T23:59:59Z` : undefined,
        })
      : this.service.getRecentDocuments({
          pageNo: 1,
          pageSize: 50,
          direction: this.portalDirection() || undefined,
        });

    req$.subscribe({
      next: res => {
        this.portalLoading.set(false);
        if (res.isSuccess === false) {
          this.toaster.error(res.errorMessage || this.l.instant('::FailedToLoadEInvoices'));
          this.portalDocs.set([]);
          return;
        }
        this.portalDocs.set(res.documents ?? []);
      },
      error: (err: any) => {
        this.portalLoading.set(false);
        this.toaster.error(extractAbpErrorMessage(err, this.l.instant('::FailedToLoadEInvoices')));
      },
    });
  }

  viewRawDocument(doc: LhdnRecentDocumentDto): void {
    if (!doc.uuid || this.loadingRawUuid() === doc.uuid) return;
    this.loadingRawUuid.set(doc.uuid);
    this.service.getDocumentRaw(doc.uuid).subscribe({
      next: res => {
        this.loadingRawUuid.set(null);
        if (res.isSuccess === false) {
          this.toaster.error(res.errorMessage || this.l.instant('::OperationFailed'));
          return;
        }
        this.detailTarget.set({
          id: doc.uuid!,
          sourceDocumentType: doc.typeName || 'LhdnDocument',
          sourceDocumentNumber: res.internalId ?? doc.internalId ?? doc.uuid,
          documentUuid: res.uuid ?? doc.uuid,
          submissionUid: doc.submissionUid,
          longId: doc.longId,
          qrCodeUrl: doc.qrCodeUrl,
          status: res.status ?? doc.status,
          submittedAt: doc.dateTimeIssued,
          validatedAt: doc.dateTimeValidated,
          rawResponse: res.document || res.rawJson || '',
        } as EInvoiceSubmissionDto);
      },
      error: (err: any) => {
        this.loadingRawUuid.set(null);
        this.toaster.error(extractAbpErrorMessage(err, this.l.instant('::OperationFailed')));
      },
    });
  }

  isPortalRejectionWindowExpired(doc: LhdnRecentDocumentDto): boolean {
    const ref = doc?.dateTimeReceived || doc?.dateTimeValidated || doc?.dateTimeIssued;
    if (!ref) return false;
    const refMs = Date.parse(ref);
    if (Number.isNaN(refMs)) return false;
    return Date.now() - refMs > 72 * 60 * 60 * 1000;
  }

  openPortalRejectModal(doc: LhdnRecentDocumentDto): void {
    if (!doc.uuid || this.isPortalRejectionWindowExpired(doc)) return;
    this.rejectPortalUuid.set(doc.uuid);
    this.rejectTarget.set({
      id: doc.uuid,
      sourceDocumentType: doc.typeName || 'LhdnDocument',
      sourceDocumentNumber: doc.internalId ?? doc.uuid,
      documentUuid: doc.uuid,
      status: doc.status,
    } as EInvoiceSubmissionDto);
    this.rejectReason.set('');
  }

  openRejectModal(inv: EInvoiceSubmissionDto): void {
    if (this.isCancellationWindowExpired(inv)) return;
    this.rejectPortalUuid.set(null);
    this.rejectTarget.set(inv);
    this.rejectReason.set('');
  }

  closeRejectModal(): void {
    if (this.isRejecting()) return;
    this.rejectPortalUuid.set(null);
    this.rejectTarget.set(null);
    this.rejectReason.set('');
  }

  confirmReject(): void {
    const target = this.rejectTarget();
    const reason = this.rejectReason().trim();
    if (!target || !reason || reason.length > 300 || this.isRejecting()) return;

    this.isRejecting.set(true);
    const portalUuid = this.rejectPortalUuid();
    if (portalUuid) {
      this.service.rejectDocumentByUuid({ documentUuid: portalUuid, reason }).subscribe({
        next: () => {
          this.isRejecting.set(false);
          this.rejectPortalUuid.set(null);
          this.rejectTarget.set(null);
          this.rejectReason.set('');
          this.portalDocs.update(list => list.map(d => d.uuid === portalUuid ? { ...d, status: 'Rejected', documentStatusReason: reason } : d));
          this.toaster.success(this.l.instant('::LhdnRejectedSuccessfully'));
        },
        error: (err: any) => {
          this.isRejecting.set(false);
          this.toaster.error(extractAbpErrorMessage(err, this.l.instant('::OperationFailed')));
        },
      });
      return;
    }

    if (!target.id) {
      this.isRejecting.set(false);
      return;
    }
    this.service.reject({ submissionId: target.id, reason }).subscribe({
      next: updated => {
        this.isRejecting.set(false);
        this.rejectTarget.set(null);
        this.rejectReason.set('');
        this.items.update(list => list.map(i => i.id === updated.id ? updated : i));
        this.toaster.success(this.l.instant('::LhdnRejectedSuccessfully'));
      },
      error: (err: any) => {
        this.isRejecting.set(false);
        this.toaster.error(extractAbpErrorMessage(err, this.l.instant('::OperationFailed')));
      },
    });
  }

  refreshStatus(inv: EInvoiceSubmissionDto): void {
    if (!inv.id || this.refreshingId() === inv.id) return;
    this.refreshingId.set(inv.id);
    this.service.getStatus(inv.id).subscribe({
      next: updated => {
        this.refreshingId.set(null);
        this.items.update(list => list.map(i => i.id === updated.id ? updated : i));
        this.toaster.success(this.l.instant('::StatusRefreshed'));
      },
      error: (err: any) => {
        this.refreshingId.set(null);
        this.toaster.error(
          extractAbpErrorMessage(err, this.l.instant('::FailedToRefreshStatus'))
        );
      },
    });
  }

  isCancellationWindowExpired(inv: EInvoiceSubmissionDto): boolean {
    if (!inv?.submittedAt) return false;
    const submittedMs = Date.parse(inv.submittedAt);
    if (Number.isNaN(submittedMs)) return false;
    return Date.now() - submittedMs > 72 * 60 * 60 * 1000;
  }

  openCancelModal(inv: EInvoiceSubmissionDto): void {
    if (this.isCancellationWindowExpired(inv)) return;
    this.cancelTarget.set(inv);
    this.cancelReason.set('');
  }

  closeCancelModal(): void {
    if (this.isCancelling()) return;
    this.cancelTarget.set(null);
    this.cancelReason.set('');
  }

  confirmCancel(): void {
    const target = this.cancelTarget();
    const reason = this.cancelReason().trim();
    if (!target?.id || !reason || reason.length > 300 || this.isCancelling()) return;

    this.isCancelling.set(true);
    this.service.cancel({ submissionId: target.id, reason }).subscribe({
      next: updated => {
        this.isCancelling.set(false);
        this.cancelTarget.set(null);
        this.cancelReason.set('');
        this.items.update(list => list.map(i => i.id === updated.id ? updated : i));
        this.toaster.success(this.l.instant('::SuccessfullyCancelled'));
      },
      error: (err: any) => {
        this.isCancelling.set(false);
        this.toaster.error(
          extractAbpErrorMessage(err, this.l.instant('::CancelFailed'))
        );
      },
    });
  }

  onPageChange(event: PageEvent): void { this.currentPage = event.pageIndex; this.loadData(); }
}
