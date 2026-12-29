import { Component, inject, OnInit, signal, computed, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, RouterModule } from '@angular/router';
import { ManufacturingService } from '../../proxy/controllers/manufacturing.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { BreadcrumbComponent } from '../../shared/components/breadcrumb/breadcrumb.component';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

interface BomTreeNode {
  itemCode: string;
  itemName: string;
  quantity: number;
  uom: string;
  rate: number;
  amount: number;
  isSubAssembly: boolean;
  bomId?: string;
  children: BomTreeNode[];
  childrenLoaded?: boolean;
  loadingChildren?: boolean;
  expanded: boolean;
  level: number;
}

/**
 * BOM Tree Explorer — interactive multi-level Bill of Materials visualization.
 * Shows the complete explosion of a BOM as a hierarchical tree.
 * Per ERPNext: BOM Explorer report (gotcha #5934) — recursive CTE with phantom bubbling.
 *
 * Features:
 * - Expandable/collapsible tree nodes
 * - Sub-assembly drill-down (shows their own BOM components)
 * - Cost rollup at each level
 * - Color-coded: purchased items (blue), manufactured sub-assemblies (green)
 * - Quantity scaled to parent BOM quantity
 */
@Component({
  selector: 'app-bom-explorer',
  standalone: true,
  imports: [CommonModule, FormsModule, RouterModule, LocalizationPipe, BreadcrumbComponent],
  template: `
    <app-breadcrumb />
    <div class="container-fluid my-3">
      <div class="card">
        <div class="card-header d-flex justify-content-between align-items-center flex-wrap gap-2">
          <h5 class="mb-0"><i class="fas fa-sitemap me-2"></i>{{ '::Manufacturing:BOMExplorer' | abpLocalization }}</h5>
          <div class="d-flex align-items-center gap-2 flex-wrap">
            <input type="search" class="form-control form-control-sm" style="width:180px"
              [ngModel]="bomSearchTerm()" (ngModelChange)="bomSearchTerm.set($event)"
              [placeholder]="'::FilterBOMs' | abpLocalization" />
            <select class="form-select form-select-sm" style="width:280px" [(ngModel)]="selectedBomId" (ngModelChange)="loadBomTree()">
              <option value="">{{ '::SelectBOM' | abpLocalization }}</option>
              @for (bom of filteredBoms(); track bom.id) {
                <option [value]="bom.id">{{ bom.bomNumber }} — {{ bom.itemName }}</option>
              }
            </select>
            @if (selectedBomId) {
              <button type="button" class="btn btn-sm btn-outline-secondary" (click)="clearSelection()" [title]="'::Clear' | abpLocalization">
                <i class="fas fa-times"></i>
              </button>
              <a class="btn btn-sm btn-outline-primary" [routerLink]="['/manufacturing/bom/detail', selectedBomId]">
                <i class="fas fa-external-link-alt me-1"></i>{{ '::OpenBOM' | abpLocalization }}
              </a>
            }
            <button class="btn btn-sm btn-outline-secondary" (click)="expandAll()" [disabled]="!tree()">
              <i class="fas fa-expand-alt"></i>
            </button>
            <button class="btn btn-sm btn-outline-secondary" (click)="collapseAll()" [disabled]="!tree()">
              <i class="fas fa-compress-alt"></i>
            </button>
          </div>
        </div>
        <div class="card-body">
          @if (loading()) {
            <div class="text-center py-5"><div class="spinner-border text-primary"></div></div>
          } @else if (!tree()) {
            <div class="text-center py-5 text-muted">
              <i class="fas fa-sitemap fa-3x mb-3 d-block opacity-50"></i>
              <p>Select a Bill of Materials to explore its component tree.</p>
            </div>
          } @else {
            <!-- Summary bar -->
            <div class="d-flex gap-4 mb-3 p-2 bg-light rounded">
              <div><small class="text-muted">FG Item:</small> <strong>{{ tree()!.itemCode }}</strong> — {{ tree()!.itemName }}</div>
              <div><small class="text-muted">Total Cost:</small> <strong>{{ totalCost() | number:'1.2-2' }}</strong></div>
              <div><small class="text-muted">Components:</small> <strong>{{ totalComponents() }}</strong></div>
            </div>

            <!-- Tree table -->
            <div class="table-responsive">
              <table class="table table-sm table-hover mb-0 bom-tree-table">
                <thead class="table-dark">
                  <tr>
                    <th style="min-width:350px">{{ '::Item' | abpLocalization }}</th>
                    <th class="text-end" style="width:100px">{{ '::Qty' | abpLocalization }}</th>
                    <th style="width:60px">{{ '::UOM' | abpLocalization }}</th>
                    <th class="text-end" style="width:120px">{{ '::Rate' | abpLocalization }}</th>
                    <th class="text-end" style="width:120px">{{ '::Amount' | abpLocalization }}</th>
                  </tr>
                </thead>
                <tbody>
                  @for (row of flattenedTree(); track row.itemCode + '-' + row.level + '-' + $index) {
                    <tr [class.table-success]="row.isSubAssembly" [class.fw-bold]="row.isSubAssembly">
                      <td>
                        <span [style.padding-left.px]="row.level * 24">
                          @if (row.isSubAssembly) {
                            <button class="btn btn-link btn-sm p-0 me-1" (click)="toggleNode(row)" [disabled]="row.loadingChildren">
                              @if (row.loadingChildren) {
                                <i class="fas fa-spinner fa-spin"></i>
                              } @else {
                                <i class="fas" [class.fa-caret-down]="row.expanded" [class.fa-caret-right]="!row.expanded"></i>
                              }
                            </button>
                            <i class="fas fa-cogs me-1 text-success"></i>
                          } @else {
                            <span class="me-3"></span>
                            <i class="fas fa-cube me-1 text-primary"></i>
                          }
                          <span class="font-monospace small">{{ row.itemCode }}</span>
                          <span class="ms-2 text-muted">{{ row.itemName }}</span>
                        </span>
                      </td>
                      <td class="text-end">{{ row.quantity | number:'1.2-4' }}</td>
                      <td>{{ row.uom }}</td>
                      <td class="text-end">{{ row.rate | number:'1.2-2' }}</td>
                      <td class="text-end">{{ row.amount | number:'1.2-2' }}</td>
                    </tr>
                  }
                </tbody>
              </table>
            </div>
          }
        </div>
      </div>
    </div>
  `,
  changeDetection: ChangeDetectionStrategy.Eager,
  styles: [`
    .bom-tree-table tr.table-success { background: rgba(25, 135, 84, 0.05) !important; }
    .bom-tree-table .btn-link { text-decoration: none; }
  `],
})
export class BomExplorerComponent implements OnInit {
  private mfgService = inject(ManufacturingService);
  private route = inject(ActivatedRoute);
  private toaster = inject(ToasterService);
  private companyContext = inject(CompanyContextService, { optional: true });

  loading = signal(false);
  tree = signal<BomTreeNode | null>(null);
  availableBoms = signal<any[]>([]);
  bomSearchTerm = signal('');
  private selectedBomIdSignal = signal('');

  get selectedBomId(): string {
    return this.selectedBomIdSignal();
  }
  set selectedBomId(value: string) {
    this.selectedBomIdSignal.set(value ?? '');
  }

  /** Per ERPNext PR #71108 (BomBrowser.vue): filter BOM selector by number, item code, or item name while keeping current selection visible. */
  filteredBoms = computed(() => {
    const term = this.bomSearchTerm().trim().toLowerCase();
    const list = this.availableBoms();
    const currentId = this.selectedBomIdSignal();
    if (!term) return list;
    return list.filter((b: any) =>
      (currentId && b.id === currentId)
      || (b.bomNumber ?? '').toLowerCase().includes(term)
      || (b.itemCode ?? '').toLowerCase().includes(term)
      || (b.itemName ?? '').toLowerCase().includes(term)
    );
  });

  totalCost = signal(0);
  totalComponents = signal(0);

  clearSelection(): void {
    this.selectedBomId = '';
    this.tree.set(null);
    this.totalCost.set(0);
    this.totalComponents.set(0);
  }

  ngOnInit(): void {
    this.loadBomList();
    // If navigated with bomId param, auto-load
    const bomId = this.route.snapshot.queryParamMap.get('bomId');
    if (bomId) {
      this.selectedBomId = bomId;
      this.loadBomTree();
    }
  }

  loadBomList(): void {
    const companyId = this.companyContext?.currentCompanyId?.() || undefined;
    this.mfgService.getBomList({ companyId, skipCount: 0, maxResultCount: 200 } as any).subscribe({
      next: (res: any) => this.availableBoms.set(res?.items ?? []),
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  loadBomTree(): void {
    if (!this.selectedBomId) { this.tree.set(null); return; }
    this.loading.set(true);
    this.mfgService.getBom(this.selectedBomId).subscribe({
      next: (bom: any) => {
        const rootNode = this.buildTree(bom, 0, 1);
        this.tree.set(rootNode);
        this.totalCost.set(rootNode.amount);
        this.totalComponents.set(this.countComponents(rootNode));
        this.loading.set(false);
      },
      error: (err: any) => {
        this.loading.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      },
    });
  }

  private buildTree(bom: any, level: number, parentQty: number): BomTreeNode {
    const bomQty = bom.quantity && bom.quantity > 0 ? bom.quantity : 1;
    const node: BomTreeNode = {
      itemCode: bom.itemCode || bom.bomNumber || '',
      itemName: bom.itemName || '',
      quantity: bom.quantity ?? 1,
      uom: bom.uom || bom.stockUom || 'Unit',
      rate: (bom.totalCost ?? 0) / bomQty,
      amount: bom.totalCost ?? 0,
      isSubAssembly: false,
      bomId: bom.id,
      children: [],
      childrenLoaded: true,
      expanded: level < 2, // Auto-expand first 2 levels
      level,
    };

    if (bom.items) {
      node.children = this.mapBomItemsToNodes(bom.items, level + 1, parentQty);
    }

    return node;
  }

  /**
   * Maps BOM item rows to tree nodes per ERPNext PR #70428 (BOM Browser):
   * row qty is expressed in the BOM row's UOM, falling back to stockUom when unset.
   */
  private mapBomItemsToNodes(items: any[], level: number, scaleFactor: number): BomTreeNode[] {
    return items.map((item: any) => {
      const scaledQty = (item.quantity ?? 0) * scaleFactor;
      const isSub = !!item.subBomId;
      return {
        itemCode: item.itemCode || item.itemName || '',
        itemName: item.itemName || '',
        quantity: scaledQty,
        uom: item.uom || item.stockUom || 'Unit',
        rate: item.rate ?? 0,
        amount: scaledQty * (item.rate ?? 0),
        isSubAssembly: isSub,
        bomId: item.subBomId,
        children: [],
        childrenLoaded: !isSub,
        loadingChildren: false,
        expanded: false,
        level,
      };
    });
  }

  private countComponents(node: BomTreeNode): number {
    let count = node.children.length;
    for (const child of node.children) {
      count += this.countComponents(child);
    }
    return count;
  }

  flattenedTree(): BomTreeNode[] {
    const result: BomTreeNode[] = [];
    if (!this.tree()) return result;
    this.flattenNode(this.tree()!, result);
    return result;
  }

  private flattenNode(node: BomTreeNode, result: BomTreeNode[]): void {
    for (const child of node.children) {
      result.push(child);
      if (child.expanded && child.children.length > 0) {
        this.flattenNode(child, result);
      }
    }
  }

  toggleNode(node: BomTreeNode): void {
    if (node.isSubAssembly && node.bomId && !node.childrenLoaded && !node.loadingChildren) {
      node.loadingChildren = true;
      this.tree.set({ ...this.tree()! });
      this.mfgService.getBom(node.bomId).subscribe({
        next: (subBom: any) => {
          const subBomQty = subBom?.quantity && subBom.quantity > 0 ? subBom.quantity : 1;
          const scaleFactor = node.quantity / subBomQty;
          node.children = this.mapBomItemsToNodes(subBom?.items ?? [], node.level + 1, scaleFactor);
          node.childrenLoaded = true;
          node.loadingChildren = false;
          node.expanded = true;
          if (this.tree()) {
            this.totalComponents.set(this.countComponents(this.tree()!));
            this.tree.set({ ...this.tree()! });
          }
        },
        error: (err: any) => {
          node.loadingChildren = false;
          if (this.tree()) {
            this.tree.set({ ...this.tree()! });
          }
          this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
        },
      });
      return;
    }

    node.expanded = !node.expanded;
    // Force re-render by recreating tree signal
    if (this.tree()) {
      this.tree.set({ ...this.tree()! });
    }
  }

  expandAll(): void {
    if (!this.tree()) return;
    this.setExpandAll(this.tree()!, true);
    this.tree.set({ ...this.tree()! });
  }

  collapseAll(): void {
    if (!this.tree()) return;
    this.setExpandAll(this.tree()!, false);
    this.tree.set({ ...this.tree()! });
  }

  private setExpandAll(node: BomTreeNode, expanded: boolean): void {
    node.expanded = expanded;
    for (const child of node.children) {
      this.setExpandAll(child, expanded);
    }
  }
}
