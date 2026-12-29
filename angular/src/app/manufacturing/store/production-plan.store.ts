import { signalStore, withState, withMethods, patchState } from '@ngrx/signals';
import { withEntities, setAllEntities, addEntity, updateEntity, removeEntity } from '@ngrx/signals/entities';
import { rxMethod } from '@ngrx/signals/rxjs-interop';
import { inject } from '@angular/core';
import { pipe, switchMap, tap, catchError, EMPTY } from 'rxjs';
import { ToasterService } from '@abp/ng.theme.shared';
import { ProductionPlanService } from '../../proxy/manufacturing/production-plan.service';
import type { ProductionPlanDto, GetProductionPlanListDto } from '../../proxy/manufacturing/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

type PPEntity = ProductionPlanDto & { id: string };

export const ProductionPlanStore = signalStore(
  { providedIn: 'root' },
  withState({ totalCount: 0, isLoading: false, selectedPlan: null as ProductionPlanDto | null }),
  withEntities<PPEntity>(),
  withMethods((store, service = inject(ProductionPlanService), toaster = inject(ToasterService)) => ({
    load: rxMethod<GetProductionPlanListDto>(
      pipe(
        tap(() => patchState(store, { isLoading: true })),
        switchMap((query) => service.getList(query).pipe(
          tap((result) => {
            patchState(store, setAllEntities((result.items ?? []) as PPEntity[], { selectId: (e) => e.id! }));
            patchState(store, { totalCount: result.totalCount ?? 0, isLoading: false });
          }),
          catchError((err) => { patchState(store, { isLoading: false }); toaster.error(extractAbpErrorMessage(err, '::FailedToLoad')); return EMPTY; }),
        )),
      )
    ),
    loadOne: rxMethod<string>(
      pipe(
        tap(() => patchState(store, { isLoading: true })),
        switchMap((id) => service.get(id).pipe(
          tap((plan) => patchState(store, { selectedPlan: plan, isLoading: false })),
          catchError((err) => { patchState(store, { isLoading: false }); toaster.error(extractAbpErrorMessage(err, '::FailedToLoad')); return EMPTY; }),
        )),
      )
    ),
    create: rxMethod<any>(
      pipe(
        switchMap((input) => service.create(input).pipe(
          tap((created) => { patchState(store, addEntity(created as PPEntity, { selectId: (e) => e.id! })); toaster.success('::SuccessfullyCreated'); }),
          catchError((err) => { toaster.error(extractAbpErrorMessage(err, '::CreateFailed')); return EMPTY; }),
        )),
      )
    ),
    submit: rxMethod<string>(
      pipe(
        switchMap((id) => service.submit(id).pipe(
          tap((updated) => {
            patchState(store, updateEntity({ id: updated.id!, changes: updated as PPEntity }));
            patchState(store, { selectedPlan: updated });
            toaster.success('::SuccessfullySubmitted');
          }),
          catchError((err) => { toaster.error(extractAbpErrorMessage(err, '::SubmitFailed')); return EMPTY; }),
        )),
      )
    ),
    calculateMaterials: rxMethod<string>(
      pipe(
        switchMap((id) => service.calculateMaterialRequirements(id).pipe(
          tap((updated) => {
            patchState(store, updateEntity({ id: updated.id!, changes: updated as PPEntity }));
            patchState(store, { selectedPlan: updated });
            toaster.success('::SuccessfullyCalculated');
          }),
          catchError((err) => { toaster.error(extractAbpErrorMessage(err, '::CalculationFailed')); return EMPTY; }),
        )),
      )
    ),
    generateWorkOrders: rxMethod<string>(
      pipe(
        switchMap((id) => service.generateWorkOrders(id).pipe(
          tap((updated) => {
            patchState(store, updateEntity({ id: updated.id!, changes: updated as PPEntity }));
            patchState(store, { selectedPlan: updated });
            toaster.success('::SuccessfullyGenerated');
          }),
          catchError((err) => { toaster.error(extractAbpErrorMessage(err, '::GenerationFailed')); return EMPTY; }),
        )),
      )
    ),
    generateMaterialRequests: rxMethod<string>(
      pipe(
        switchMap((id) => service.generateMaterialRequests(id).pipe(
          tap((updated) => {
            patchState(store, updateEntity({ id: updated.id!, changes: updated as PPEntity }));
            patchState(store, { selectedPlan: updated });
            toaster.success('::SuccessfullyGenerated');
          }),
          catchError((err) => { toaster.error(extractAbpErrorMessage(err, '::GenerationFailed')); return EMPTY; }),
        )),
      )
    ),
    cancel: rxMethod<string>(
      pipe(
        switchMap((id) => service.cancel(id).pipe(
          tap((updated) => {
            patchState(store, updateEntity({ id: updated.id!, changes: updated as PPEntity }));
            patchState(store, { selectedPlan: updated });
            toaster.success('::SuccessfullyCancelled');
          }),
          catchError((err) => { toaster.error(extractAbpErrorMessage(err, '::CancelFailed')); return EMPTY; }),
        )),
      )
    ),
    close: rxMethod<string>(
      pipe(
        switchMap((id) => service.close(id).pipe(
          tap((updated) => {
            patchState(store, updateEntity({ id: updated.id!, changes: updated as PPEntity }));
            patchState(store, { selectedPlan: updated });
            toaster.success('::SuccessfullyClosed');
          }),
          catchError((err) => { toaster.error(extractAbpErrorMessage(err, '::CloseFailed')); return EMPTY; }),
        )),
      )
    ),
    reopen: rxMethod<string>(
      pipe(
        switchMap((id) => service.reopen(id).pipe(
          tap((updated) => {
            patchState(store, updateEntity({ id: updated.id!, changes: updated as PPEntity }));
            patchState(store, { selectedPlan: updated });
            toaster.success('::SuccessfullyReopened');
          }),
          catchError((err) => { toaster.error(extractAbpErrorMessage(err, '::ReopenFailed')); return EMPTY; }),
        )),
      )
    ),
  })),
);
