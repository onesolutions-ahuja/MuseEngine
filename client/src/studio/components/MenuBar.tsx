import type { ReactNode } from 'react'
import type { StudioComponent } from '../design-model'
import { displayText } from './style'
import type { LeafProps } from './Button'

export interface ContainerProps {
  component: StudioComponent
  hasError: boolean
  children: ReactNode
  onSelect?: (id: string) => void
}

/**
 * A container: a box that holds nested components inside it.
 * Children are positioned relative to the container.
 */
export function StudioContainer({ component, children, onSelect }: ContainerProps) {
  return (
    <div
      className="studio-container"
      onClick={(e) => {
        e.stopPropagation()
        onSelect?.(component.id)
      }}
    >
      {children}
    </div>
  )
}

export interface MenuBarProps {
  component: StudioComponent
  hasError: boolean
  /** The menuitem children, already rendered by the renderer. */
  children: ReactNode
}

/**
 * A menubar the user makes themselves — there is no preset navigation.
 * Its menuitem children are laid out in a row; clicking one navigates
 * (handled by the renderer's onActivate, using props.targetPage).
 */
export function StudioMenuBar({ component, children }: MenuBarProps) {
  const label = component.bindings['label'] ?? (typeof component.props['label'] === 'string' ? component.props['label'] : '')
  return (
    <nav className="studio-menubar" aria-label={label || component.name}>
      {children}
    </nav>
  )
}

export interface MenuItemProps extends LeafProps {
  /** The page this item navigates to, from props.targetPage. */
  targetPage?: string
}

/** One item in a menubar. Click navigates to props.targetPage. */
export function StudioMenuItem({ component, onActivate }: MenuItemProps) {
  const label = displayText(component, 'label', component.name)
  return (
    <button
      type="button"
      className="studio-menuitem"
      onClick={(e) => {
        e.stopPropagation()
        onActivate?.(component)
      }}
    >
      {label}
    </button>
  )
}
