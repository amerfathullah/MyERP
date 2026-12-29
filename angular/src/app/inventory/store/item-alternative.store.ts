import { signalStore, withState, withComputed, withMethods, patchState } from '@ngrx/signals';
import { withEntities, setAllEntities, addEntity, updateEntity, removeEntity, type EntityId } from '@ngrx/signals/entities';
import { rxMethod } from '@ngrx/signals/rxjs-interop';
import { computed, inject } from '@angular/core';
import { pipe, switchMap, tap, catchError, EMPTY, map } from 'rxjs';
import { ToasterService } from '@abp/ng.theme.shared';
import { ItemAlternativeService } from '../../proxy/inventory/item-alternative.service';
import type { ItemAlternativeDto, CreateUpdateItemAlternativeDto } from '../../proxy/inventory/models';
import type { PagedAndSortedResultRequestDto } from '@abp/ng.core';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

type ItemAlternativeEntity = ItemAlternativeDto & { id: EntityId };

export const ItemAlternativeStore = signalStore(
  { providedIn: 'root' },
  withState({
    totalCount: 0,
    isLoading: false,
    selectedId: null as string | null,
  }),
  withEntities<ItemAlternativeEntity>(),
  withComputed((store) => ({
    selectedEntry: computed(() => store.entityMap()[store.selectedId() ?? '']),
    hasEntries: computed(() => store.ids().length > 0),
  })),
  withMethods((store, service = inject(ItemAlternativeService), toaster = inject(ToasterService)) => ({
    load: rxMethod<PagedAndSortedResultRequestDto>(
      pipe(
        tap(() => patchState(store, { isLoading: true })),
        switchMap((query) => service.getList(query).pipe(
          tap((result) => {
            patchState(store, setAllEntities((result.items ?? []) as ItemAlternativeEntity[]));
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

    create: rxMethod<CreateUpdateItemAlternativeDto>(
      pipe(
        tap(() => patchState(store, { isLoading: true })),
        switchMap((input) => service.create(input).pipe(
          tap((created) => {
            patchState(store, addEntity(created as ItemAlternativeEntity));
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

    update: rxMethod<{ id: string; input: CreateUpdateItemAlternativeDto }>(
      pipe(
        tap(() => patchState(store, { isLoading: true })),
        switchMap(({ id, input }) => service.update(id, input).pipe(
          tap((updated) => {
            patchState(store, updateEntity({ id: updated.id as EntityId, changes: updated as ItemAlternativeEntity }));
            patchState(store, { isLoading: false });
            toaster.success('::SuccessfullySaved');
          }),
          catchError((err) => {
            patchState(store, { isLoading: false });
            toaster.error(extractAbpErrorMessage(err, '::UpdateFailed'));
            return EMPTY;
          }),
        )),
      )
    ),

    delete: rxMethod<string>(
      pipe(
        tap(() => patchState(store, { isLoading: true })),
        switchMap((id) => service.delete(id).pipe(
          map(() => id),
          tap((id) => {
            patchState(store, removeEntity(id));
            patchState(store, { isLoading: false });
            toaster.success('::SuccessfullyDeleted');
          }),
          catchError((err) => {
            patchState(store, { isLoading: false });
            toaster.error(extractAbpErrorMessage(err, '::DeleteFailed'));
            return EMPTY;
          }),
        )),
      )
    ),

    select(id: string | null) {
      patchState(store, { selectedId: id });
    },
  })),
);
