import type { StudioComponent } from '../design-model'
import { displayText } from './style'

export interface LeafProps {
  component: StudioComponent
  /** True when this component has a broken link or incomplete formula. */
  hasError: boolean
  /** Called when the user clicks the component in the studio. */
  onActivate?: (component: StudioComponent) => void
}

/** A clickable button. Label comes from props.label, or a @ binding on `label`. */
export function StudioButton({ component, onActivate }: LeafProps) {
  const label = displayText(component, 'label', component.name)
  return (
    <button
      type="button"
      className="studio-button"
      onClick={(e) => {
        e.stopPropagation()
        onActivate?.(component)
      }}
    >
      {label}
    </button>
  )
}
