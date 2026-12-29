import { signalStore, withState, withComputed, withMethods, patchState } from '@ngrx/signals';
import { withEntities, setAllEntities, addEntity, updateEntity, type EntityId } from '@ngrx/signals/entities';
import { rxMethod } from '@ngrx/signals/rxjs-interop';
import { computed, inject } from '@angular/core';
import { pipe, switchMap, tap, catchError, EMPTY } from 'rxjs';
import { ToasterService } from '@abp/ng.theme.shared';
import { JournalEntryService } from '../../proxy/accounting/journal-entry.service';
import type { JournalEntryDto, CreateJournalEntryDto } from '../../proxy/accounting/models';
import type { PagedAndSortedResultRequestDto } from '@abp/ng.core';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

type JournalEntryEntity = JournalEntryDto & { id: EntityId };

export interface JournalEntryFilter {
  status?: string;
  dateFrom?: string;
  dateTo?: string;
}

export const JournalEntryStore = signalStore(
  { providedIn: 'root' },
  withState({
    filter: {} as JournalEntryFilter,
    totalCount: 0,
    isLoading: false,
    selectedId: null as string | null,
  }),
  withEntities<JournalEntryEntity>(),
  withComputed((store) => ({
    selectedEntry: computed(() => store.entityMap()[store.selectedId() ?? '']),
    hasEntries: computed(() => store.ids().length > 0),
  })),
  withMethods((store, service = inject(JournalEntryService), toaster = inject(ToasterService)) => ({
    load: rxMethod<any>(
      pipe(
        tap(() => patchState(store, { isLoading: true })),
        switchMap((query) => service.getList(query).pipe(
          tap((result) => {
            patchState(store, setAllEntities((result.items ?? []) as JournalEntryEntity[]));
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

    create: rxMethod<CreateJournalEntryDto>(
      pipe(
        tap(() => patchState(store, { isLoading: true })),
        switchMap((input) => service.create(input).pipe(
          tap((created) => {
            patchState(store, addEntity(created as JournalEntryEntity));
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

    postEntry: rxMethod<string>(
      pipe(
        switchMap((id) => service.post(id).pipe(
          tap((updated) => {
            patchState(store, updateEntity({ id: updated.id!, changes: updated as JournalEntryEntity }));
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
            patchState(store, updateEntity({ id: updated.id!, changes: updated as JournalEntryEntity }));
            toaster.success('::SuccessfullyCancelled');
          }),
          catchError((err) => {
            toaster.error(extractAbpErrorMessage(err, '::CancelFailed'));
            return EMPTY;
          }),
        )),
      )
    ),

    setFilter(filter: JournalEntryFilter) {
      patchState(store, { filter });
    },
    select(id: string | null) {
      patchState(store, { selectedId: id });
    },
  })),
);
