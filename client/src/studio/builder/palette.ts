// Component palette for the App Studio drag-drop builder.
// Each entry is one draggable item in the palette. The builder turns a
// palette drop into a StudioComponent via createEmptyComponent() from
// the frozen design-model contract.
import type { ComponentType } from '../design-model'

export interface PaletteItem {
  type: ComponentType
  label: string
  hint: string
  /** Can other components be dropped inside this one? */
  isContainer: boolean
}

export const PALETTE: PaletteItem[] = [
  { type: 'button', label: 'Button', hint: 'Clickable button', isContainer: false },
  { type: 'text', label: 'Text', hint: 'Label or heading', isContainer: false },
  { type: 'input', label: 'Input', hint: 'Text field', isContainer: false },
  { type: 'list', label: 'List', hint: 'List bound to data', isContainer: false },
  { type: 'table', label: 'Table', hint: 'Rows bound to data', isContainer: false },
  { type: 'image', label: 'Image', hint: 'Assets library or @field', isContainer: false },
  { type: 'container', label: 'Container', hint: 'Holds other components', isContainer: true },
  { type: 'menubar', label: 'Menu bar', hint: 'Navigation bar you make', isContainer: true },
  { type: 'menuitem', label: 'Menu item', hint: 'Goes inside a menu bar', isContainer: false },
]

export function paletteItem(type: ComponentType): PaletteItem {
  return PALETTE.find((p) => p.type === type) ?? PALETTE[0]
}

/** Default props for a fresh component of a type. */
export function defaultProps(type: ComponentType): Record<string, unknown> {
  switch (type) {
    case 'button':
      return { label: 'Button' }
    case 'text':
      return { text: 'Text' }
    case 'input':
      return { placeholder: 'Type here' }
    case 'list':
      return { binding: '' }
    case 'table':
      return { binding: '' }
    case 'image':
      return { src: '' }
    case 'menubar':
      return {}
    case 'menuitem':
      return { label: 'Menu', targetPage: '' }
    case 'container':
      return {}
  }
}
