import { signalStore, withState, withComputed, withMethods, patchState } from '@ngrx/signals';
import { withEntities, setAllEntities, addEntity, updateEntity, removeEntity, type EntityId } from '@ngrx/signals/entities';
import { rxMethod } from '@ngrx/signals/rxjs-interop';
import { computed, inject } from '@angular/core';
import { pipe, switchMap, tap, catchError, EMPTY, map } from 'rxjs';
import { ToasterService } from '@abp/ng.theme.shared';
import { DeliveryTripService } from '../../proxy/inventory/delivery-trip.service';
import type { DeliveryTripDto, CreateUpdateDeliveryTripDto } from '../../proxy/inventory/models';
import type { PagedAndSortedResultRequestDto } from '@abp/ng.core';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

type DeliveryTripEntity = DeliveryTripDto & { id: EntityId };

export const DeliveryTripStore = signalStore(
  { providedIn: 'root' },
  withState({
    totalCount: 0,
    isLoading: false,
    selectedId: null as string | null,
  }),
  withEntities<DeliveryTripEntity>(),
  withComputed((store) => ({
    selectedEntry: computed(() => store.entityMap()[store.selectedId() ?? '']),
    hasEntries: computed(() => store.ids().length > 0),
  })),
  withMethods((store, service = inject(DeliveryTripService), toaster = inject(ToasterService)) => ({
    load: rxMethod<PagedAndSortedResultRequestDto>(
      pipe(
        tap(() => patchState(store, { isLoading: true })),
        switchMap((query) => service.getList(query).pipe(
          tap((result) => {
            patchState(store, setAllEntities((result.items ?? []) as DeliveryTripEntity[]));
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

    create: rxMethod<CreateUpdateDeliveryTripDto>(
      pipe(
        tap(() => patchState(store, { isLoading: true })),
        switchMap((input) => service.create(input).pipe(
          tap((created) => {
            patchState(store, addEntity(created as DeliveryTripEntity));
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

    update: rxMethod<{ id: string; input: CreateUpdateDeliveryTripDto }>(
      pipe(
        tap(() => patchState(store, { isLoading: true })),
        switchMap(({ id, input }) => service.update(id, input).pipe(
          tap((updated) => {
            patchState(store, updateEntity({ id: updated.id as EntityId, changes: updated as DeliveryTripEntity }));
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

    schedule: rxMethod<string>(
      pipe(
        switchMap((id) => service.schedule(id).pipe(
          tap((updated) => {
            patchState(store, updateEntity({ id: updated.id!, changes: updated as DeliveryTripEntity }));
            toaster.success('::SuccessfullyScheduled');
          }),
          catchError((err) => {
            toaster.error(extractAbpErrorMessage(err, '::ScheduleFailed'));
            return EMPTY;
          }),
        )),
      )
    ),

    startTransit: rxMethod<string>(
      pipe(
        switchMap((id) => service.startTransit(id).pipe(
          tap((updated) => {
            patchState(store, updateEntity({ id: updated.id!, changes: updated as DeliveryTripEntity }));
            toaster.success('::TransitStarted');
          }),
          catchError((err) => {
            toaster.error(extractAbpErrorMessage(err, '::StartTransitFailed'));
            return EMPTY;
          }),
        )),
      )
    ),

    complete: rxMethod<string>(
      pipe(
        switchMap((id) => service.complete(id).pipe(
          tap((updated) => {
            patchState(store, updateEntity({ id: updated.id!, changes: updated as DeliveryTripEntity }));
            toaster.success('::SuccessfullyCompleted');
          }),
          catchError((err) => {
            toaster.error(extractAbpErrorMessage(err, '::CompleteFailed'));
            return EMPTY;
          }),
        )),
      )
    ),

    cancel: rxMethod<string>(
      pipe(
        switchMap((id) => service.cancel(id).pipe(
          tap((updated) => {
            patchState(store, updateEntity({ id: updated.id!, changes: updated as DeliveryTripEntity }));
            toaster.success('::SuccessfullyCancelled');
          }),
          catchError((err) => {
            toaster.error(extractAbpErrorMessage(err, '::CancelFailed'));
            return EMPTY;
          }),
        )),
      )
    ),

    notifyCustomers: rxMethod<string>(
      pipe(
        switchMap((id) => service.notifyCustomers(id).pipe(
          tap((updated) => {
            patchState(store, updateEntity({ id: updated.id!, changes: updated as DeliveryTripEntity }));
            toaster.success('::CustomersNotified');
          }),
          catchError((err) => {
            toaster.error(extractAbpErrorMessage(err, '::NotifyCustomersFailed'));
            return EMPTY;
          }),
        )),
      )
    ),

    calculateArrivalTimes: rxMethod<string>(
      pipe(
        switchMap((id) => service.calculateArrivalTimes(id, { averageSpeedKmH: 40 }).pipe(
          tap((updated) => {
            patchState(store, updateEntity({ id: updated.id!, changes: updated as DeliveryTripEntity }));
            toaster.success('::ArrivalTimesCalculated');
          }),
          catchError((err) => {
            toaster.error(extractAbpErrorMessage(err, '::CalculateArrivalTimesFailed'));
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
