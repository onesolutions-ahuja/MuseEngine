// Geometry helpers for the builder canvas.
// Component x/y are relative to their parent (canvas for top-level
// components, the parent component for nested ones). These helpers
// resolve absolute page coordinates so drops can be hit-tested
// against containers.
import type { StudioComponent } from '../design-model'

/** Absolute page position of a component (parents summed up). */
export function absPosition(
  components: StudioComponent[],
  comp: StudioComponent,
): { x: number; y: number } {
  let x = comp.x
  let y = comp.y
  let parentId = comp.parentId
  const seen = new Set<string>()
  while (parentId && !seen.has(parentId)) {
    seen.add(parentId)
    const parent = components.find((c) => c.id === parentId)
    if (!parent) break
    x += parent.x
    y += parent.y
    parentId = parent.parentId
  }
  return { x, y }
}

/** True when point (px, py) in page coordinates is inside the component. */
export function containsPoint(
  components: StudioComponent[],
  comp: StudioComponent,
  px: number,
  py: number,
): boolean {
  const abs = absPosition(components, comp)
  return px >= abs.x && px <= abs.x + comp.width && py >= abs.y && py <= abs.y + comp.height
}

/** Is `ancestorId` an ancestor of component `id` (or the component itself)? */
export function isAncestorOrSelf(
  components: StudioComponent[],
  ancestorId: string,
  id: string,
): boolean {
  let current = components.find((c) => c.id === id)
  const seen = new Set<string>()
  while (current && !seen.has(current.id)) {
    if (current.id === ancestorId) return true
    seen.add(current.id)
    current = components.find((c) => c.id === current?.parentId)
  }
  return false
}

/**
 * Deepest container (container or menubar) at a page point, topmost
 * first. `excludeId` (and its descendants) are never a drop target —
 * a component cannot be dropped inside itself.
 */
export function containerAtPoint(
  components: StudioComponent[],
  px: number,
  py: number,
  excludeId?: string,
): StudioComponent | null {
  for (let i = components.length - 1; i >= 0; i--) {
    const comp = components[i]
    if (comp.type !== 'container' && comp.type !== 'menubar') continue
    if (excludeId && isAncestorOrSelf(components, excludeId, comp.id)) continue
    if (containsPoint(components, comp, px, py)) return comp
  }
  return null
}
