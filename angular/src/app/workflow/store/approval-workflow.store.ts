import { signalStore, withState, withComputed, withMethods, patchState } from '@ngrx/signals';
import { withEntities, setAllEntities, updateEntity, removeEntity } from '@ngrx/signals/entities';
import { rxMethod } from '@ngrx/signals/rxjs-interop';
import { computed, inject } from '@angular/core';
import { pipe, switchMap, tap, catchError, EMPTY } from 'rxjs';
import { ToasterService } from '@abp/ng.theme.shared';
import { ApprovalWorkflowService } from '../../proxy/workflow/approval-workflow.service';
import type { ApprovalRuleDto, ApprovalRequestDto } from '../../proxy/workflow/dtos/models';
import type { PagedAndSortedResultRequestDto } from '@abp/ng.core';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

type ApprovalRuleEntity = ApprovalRuleDto & { id: string };
type ApprovalRequestEntity = ApprovalRequestDto & { id: string };

export const ApprovalWorkflowStore = signalStore(
  { providedIn: 'root' },
  withState({
    totalCount: 0,
    isLoading: false,
    pendingApprovals: [] as ApprovalRequestDto[],
    pendingCount: 0,
  }),
  withEntities<ApprovalRuleEntity>(),
  withComputed((store) => ({
    activeRules: computed(() => store.entities().filter(r => r.isActive)),
  })),
  withMethods((store, service = inject(ApprovalWorkflowService), toaster = inject(ToasterService)) => ({
    loadRules: rxMethod<PagedAndSortedResultRequestDto>(
      pipe(
        tap(() => patchState(store, { isLoading: true })),
        switchMap((query) => service.getRules(query).pipe(
          tap((result) => {
            patchState(store, setAllEntities((result.items ?? []) as ApprovalRuleEntity[], { selectId: (e) => e.id! }));
            patchState(store, { totalCount: result.totalCount ?? 0, isLoading: false });
          }),
          catchError((err) => {
            patchState(store, { isLoading: false });
            toaster.error(extractAbpErrorMessage(err, '::FailedToLoad'));
            return EMPTY;
          }),
        )),
      )
    ),

    loadPendingApprovals: rxMethod<PagedAndSortedResultRequestDto>(
      pipe(
        tap(() => patchState(store, { isLoading: true })),
        switchMap((query) => service.getPendingApprovals(query).pipe(
          tap((result) => {
            patchState(store, {
              pendingApprovals: result.items ?? [],
              pendingCount: result.totalCount ?? 0,
              isLoading: false,
            });
          }),
          catchError((err) => {
            patchState(store, { isLoading: false });
            toaster.error(extractAbpErrorMessage(err, '::FailedToLoad'));
            return EMPTY;
          }),
        )),
      )
    ),

    approve: rxMethod<{ requestId: string; remarks?: string }>(
      pipe(
        switchMap(({ requestId, remarks }) => service.approve({ requestId, remarks }).pipe(
          tap((result) => {
            patchState(store, {
              pendingApprovals: store.pendingApprovals().filter(a => a.id !== result.id),
              pendingCount: store.pendingCount() - 1,
            });
            toaster.success('::SuccessfullyApproved');
          }),
          catchError((err) => {
            toaster.error(extractAbpErrorMessage(err, '::ApproveFailed'));
            return EMPTY;
          }),
        )),
      )
    ),

    deleteRule: rxMethod<string>(
      pipe(
        switchMap((id) => service.deleteRule(id).pipe(
          tap(() => {
            patchState(store, removeEntity(id));
            patchState(store, { totalCount: store.totalCount() - 1 });
            toaster.success('::SuccessfullyDeleted');
          }),
          catchError((err) => {
            toaster.error(extractAbpErrorMessage(err, '::FailedToDelete'));
            return EMPTY;
          }),
        )),
      )
    ),

    reject: rxMethod<{ requestId: string; remarks?: string }>(
      pipe(
        switchMap(({ requestId, remarks }) => service.reject({ requestId, remarks }).pipe(
          tap((result) => {
            patchState(store, {
              pendingApprovals: store.pendingApprovals().filter(a => a.id !== result.id),
              pendingCount: store.pendingCount() - 1,
            });
            toaster.success('::SuccessfullyRejected');
          }),
          catchError((err) => {
            toaster.error(extractAbpErrorMessage(err, '::RejectFailed'));
            return EMPTY;
          }),
        )),
      )
    ),
  })),
);
