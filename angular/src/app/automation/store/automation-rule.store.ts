import { signalStore, withState, withMethods, patchState } from '@ngrx/signals';
import { withEntities, setAllEntities, addEntity, updateEntity, removeEntity } from '@ngrx/signals/entities';
import { rxMethod } from '@ngrx/signals/rxjs-interop';
import { inject } from '@angular/core';
import { pipe, switchMap, tap, catchError, EMPTY } from 'rxjs';
import { ToasterService } from '@abp/ng.theme.shared';
import { AutomationRuleService } from '../../proxy/automation/automation-rule.service';
import type { AutomationRuleDto, CreateAutomationRuleDto, UpdateAutomationRuleDto } from '../../proxy/automation/dtos/models';
import type { PagedAndSortedResultRequestDto } from '@abp/ng.core';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

type AutomationRuleEntity = AutomationRuleDto & { id: string };

export const AutomationRuleStore = signalStore(
  { providedIn: 'root' },
  withState({
    totalCount: 0,
    isLoading: false,
  }),
  withEntities<AutomationRuleEntity>(),
  withMethods((store, service = inject(AutomationRuleService), toaster = inject(ToasterService)) => ({
    load: rxMethod<PagedAndSortedResultRequestDto>(
      pipe(
        tap(() => patchState(store, { isLoading: true })),
        switchMap((query) => service.getList(query).pipe(
          tap((result) => {
            patchState(store, setAllEntities((result.items ?? []) as AutomationRuleEntity[], { selectId: (e) => e.id }));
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

    create: rxMethod<CreateAutomationRuleDto>(
      pipe(
        switchMap((input) => service.create(input).pipe(
          tap((created) => {
            patchState(store, addEntity(created as AutomationRuleEntity, { selectId: (e) => e.id }));
            patchState(store, { totalCount: store.totalCount() + 1 });
            toaster.success('::SuccessfullyCreated');
          }),
          catchError((err) => {
            toaster.error(extractAbpErrorMessage(err, '::CreateFailed'));
            return EMPTY;
          }),
        )),
      )
    ),

    remove: rxMethod<string>(
      pipe(
        switchMap((id) => service.delete(id).pipe(
          tap(() => {
            patchState(store, removeEntity(id));
            patchState(store, { totalCount: store.totalCount() - 1 });
            toaster.success('::SuccessfullyDeleted');
          }),
          catchError((err) => {
            toaster.error(extractAbpErrorMessage(err, '::DeleteFailed'));
            return EMPTY;
          }),
        )),
      )
    ),

    toggleActive: rxMethod<string>(
      pipe(
        switchMap((id) => service.toggleActive(id).pipe(
          tap((updated) => {
            patchState(store, updateEntity({ id: updated.id!, changes: updated as AutomationRuleEntity }));
            toaster.success(updated.isActive ? '::RuleActivated' : '::RuleDeactivated');
          }),
          catchError((err) => {
            toaster.error(extractAbpErrorMessage(err, '::ToggleFailed'));
            return EMPTY;
          }),
        )),
      )
    ),
  })),
);
