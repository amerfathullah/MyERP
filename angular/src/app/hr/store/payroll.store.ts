import { signalStore, withState, withComputed, withMethods, patchState } from '@ngrx/signals';
import { withEntities, setAllEntities, addEntity, updateEntity, type EntityId } from '@ngrx/signals/entities';
import { rxMethod } from '@ngrx/signals/rxjs-interop';
import { computed, inject } from '@angular/core';
import { pipe, switchMap, tap, catchError, EMPTY } from 'rxjs';
import { ToasterService } from '@abp/ng.theme.shared';
import { PayrollService } from '../../proxy/human-resources/payroll.service';
import type { PayrollEntryDto, CreatePayrollEntryDto } from '../../proxy/human-resources/models';
import type { PagedAndSortedResultRequestDto } from '@abp/ng.core';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

type PayrollEntity = PayrollEntryDto & { id: EntityId };

export const PayrollStore = signalStore(
  { providedIn: 'root' },
  withState({
    totalCount: 0,
    isLoading: false,
  }),
  withEntities<PayrollEntity>(),
  withComputed((store) => ({
    hasEntries: computed(() => store.ids().length > 0),
  })),
  withMethods((store, service = inject(PayrollService), toaster = inject(ToasterService)) => ({
    load: rxMethod<any>(
      pipe(
        tap(() => patchState(store, { isLoading: true })),
        switchMap((query) => service.getList(query).pipe(
          tap((result) => {
            patchState(store, setAllEntities((result.items ?? []) as PayrollEntity[]));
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

    create: rxMethod<CreatePayrollEntryDto>(
      pipe(
        tap(() => patchState(store, { isLoading: true })),
        switchMap((input) => service.create(input).pipe(
          tap((created) => {
            patchState(store, addEntity(created as PayrollEntity));
            patchState(store, { isLoading: false });
            toaster.success('::SuccessfullyCreated');
          }),
          catchError((err) => {
            patchState(store, { isLoading: false });
            toaster.error(extractAbpErrorMessage(err, '::CreateFailed'));
            return EMPTY;
          }),
        )),
      )
    ),

    submitEntry: rxMethod<string>(
      pipe(
        switchMap((id) => service.submit(id).pipe(
          tap((updated) => {
            patchState(store, updateEntity({ id: updated.id! as EntityId, changes: updated as PayrollEntity }));
            toaster.success('::SuccessfullySubmitted');
          }),
          catchError((err) => {
            toaster.error(extractAbpErrorMessage(err, '::SubmitFailed'));
            return EMPTY;
          }),
        )),
      )
    ),

    cancelEntry: rxMethod<string>(
      pipe(
        switchMap((id) => service.cancel(id).pipe(
          tap((updated) => {
            patchState(store, updateEntity({ id: updated.id! as EntityId, changes: updated as PayrollEntity }));
            toaster.success('::SuccessfullyCancelled');
          }),
          catchError((err) => {
            toaster.error(extractAbpErrorMessage(err, '::CancelFailed'));
            return EMPTY;
          }),
        )),
      )
    ),
  })),
);
