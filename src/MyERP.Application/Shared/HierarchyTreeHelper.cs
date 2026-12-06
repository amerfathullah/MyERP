using System;
using System.Collections.Generic;
using System.Linq;

namespace MyERP;

/// <summary>
/// Expands parent tree node IDs (ItemGroup, Warehouse, Territory, etc.) to include all descendants,
/// matching ERPNext NestedSet lft/rgt hierarchy filtering semantics.
/// </summary>
public static class HierarchyTreeHelper
{
    public static HashSet<Guid> ExpandDescendantIds<T>(
        Guid rootId,
        IEnumerable<T> allNodes,
        Func<T, Guid> idSelector,
        Func<T, Guid?> parentIdSelector)
    {
        var nodes = allNodes as IList<T> ?? allNodes.ToList();
        var result = new HashSet<Guid> { rootId };
        var queue = new Queue<Guid>();
        queue.Enqueue(rootId);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            foreach (var node in nodes)
            {
                var nodeId = idSelector(node);
                if (parentIdSelector(node) == current && result.Add(nodeId))
                {
                    queue.Enqueue(nodeId);
                }
            }
        }

        return result;
    }
}
