import { signalStore, withState, withMethods, patchState } from '@ngrx/signals';
import { withEntities, setAllEntities, removeEntity, updateEntity, type EntityId } from '@ngrx/signals/entities';
import { rxMethod } from '@ngrx/signals/rxjs-interop';
import { inject } from '@angular/core';
import { pipe, switchMap, tap, catchError, EMPTY } from 'rxjs';
import { ToasterService } from '@abp/ng.theme.shared';
import { StockEntryService } from '../../proxy/inventory/stock-entry.service';
import type { StockEntryDto } from '../../proxy/inventory/models';
import type { PagedAndSortedResultRequestDto } from '@abp/ng.core';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

type StockEntryEntity = StockEntryDto & { id: EntityId };

export const StockEntryStore = signalStore(
  { providedIn: 'root' },
  withState({ totalCount: 0, isLoading: false }),
  withEntities<StockEntryEntity>(),
  withMethods((store, service = inject(StockEntryService), toaster = inject(ToasterService)) => ({
    load: rxMethod<any>(
      pipe(
        tap(() => patchState(store, { isLoading: true })),
        switchMap((query) => service.getList(query).pipe(
          tap((result) => {
            patchState(store, setAllEntities((result.items ?? []) as StockEntryEntity[], { selectId: (e) => e.id }));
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
    submit: rxMethod<string>(
      pipe(
        switchMap((id) => service.submit(id).pipe(
          tap((updated) => {
            patchState(store, updateEntity({ id: updated.id!, changes: updated as StockEntryEntity }));
            toaster.success('::SuccessfullySubmitted');
          }),
          catchError((err) => {
            toaster.error(extractAbpErrorMessage(err, '::SubmitFailed'));
            return EMPTY;
          }),
        )),
      )
    ),
    postEntry: rxMethod<string>(
      pipe(
        switchMap((id) => service.post(id).pipe(
          tap((updated) => {
            patchState(store, updateEntity({ id: updated.id!, changes: updated as StockEntryEntity }));
            toaster.success('::SuccessfullyPosted');
          }),
          catchError((err) => {
            toaster.error(extractAbpErrorMessage(err, '::PostFailed'));
            return EMPTY;
          }),
        )),
      )
    ),
    cancelEntry: rxMethod<string>(
      pipe(
        switchMap((id) => service.cancel(id).pipe(
          tap((updated) => {
            patchState(store, updateEntity({ id: updated.id!, changes: updated as StockEntryEntity }));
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
