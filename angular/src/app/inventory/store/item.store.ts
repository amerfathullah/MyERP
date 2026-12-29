import { signalStore, withState, withComputed, withMethods, patchState } from '@ngrx/signals';
import { withEntities, setAllEntities, addEntity, updateEntity, removeEntity, type EntityId } from '@ngrx/signals/entities';
import { rxMethod } from '@ngrx/signals/rxjs-interop';
import { computed, inject } from '@angular/core';
import { pipe, switchMap, tap, catchError, EMPTY } from 'rxjs';
import { ToasterService } from '@abp/ng.theme.shared';
import { ItemService } from '../../proxy/inventory/item.service';
import type { ItemDto, CreateUpdateItemDto } from '../../proxy/inventory/models';
import type { PagedAndSortedResultRequestDto } from '@abp/ng.core';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

type ItemEntity = ItemDto & { id: EntityId };

export interface ItemFilter {
  itemGroup?: string;
  search?: string;
}

export const ItemStore = signalStore(
  { providedIn: 'root' },
  withState({
    filter: {} as ItemFilter,
    totalCount: 0,
    isLoading: false,
    selectedId: null as string | null,
  }),
  withEntities<ItemEntity>(),
  withComputed((store) => ({
    selectedItem: computed(() => store.entityMap()[store.selectedId() ?? '']),
    hasItems: computed(() => store.ids().length > 0),
  })),
  withMethods((store, itemService = inject(ItemService), toaster = inject(ToasterService)) => ({
    load: rxMethod<any>(
      pipe(
        tap(() => patchState(store, { isLoading: true })),
        switchMap((query) => itemService.getList(query).pipe(
          tap((result) => {
            patchState(store, setAllEntities((result.items ?? []) as ItemEntity[]));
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

    create: rxMethod<CreateUpdateItemDto>(
      pipe(
        tap(() => patchState(store, { isLoading: true })),
        switchMap((input) => itemService.create(input).pipe(
          tap((created) => {
            patchState(store, addEntity(created as ItemEntity));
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

    update: rxMethod<{ id: string; input: CreateUpdateItemDto }>(
      pipe(
        tap(() => patchState(store, { isLoading: true })),
        switchMap(({ id, input }) => itemService.update(id, input).pipe(
          tap((updated) => {
            patchState(store, updateEntity({ id: updated.id!, changes: updated as ItemEntity }));
            patchState(store, { isLoading: false });
            toaster.success('::SuccessfullyUpdated');
          }),
          catchError((err) => {
            patchState(store, { isLoading: false });
            toaster.error(extractAbpErrorMessage(err, '::UpdateFailed'));
            return EMPTY;
          }),
        )),
      )
    ),

    remove: rxMethod<string>(
      pipe(
        switchMap((id) => itemService.delete(id).pipe(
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

    setFilter(filter: ItemFilter) {
      patchState(store, { filter });
    },
    select(id: string | null) {
      patchState(store, { selectedId: id });
    },
  })),
);
