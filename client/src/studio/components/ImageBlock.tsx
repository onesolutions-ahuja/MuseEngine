import { displayText, isBindingValue, stringProp } from './style'
import type { LeafProps } from './Button'

/**
 * An image. props.src is an assets-library URL or an @ field such as
 * @user.photo — never a local file path, which would make the app folder
 * heavy. A @ binding is shown as a placeholder in the studio; the real
 * image is resolved when the app runs.
 */
export function StudioImage({ component }: LeafProps) {
  const src = stringProp(component, 'src') ?? component.bindings['src']
  const alt = displayText(component, 'alt', component.name)

  if (!src) {
    return <div className="studio-image-placeholder">No image</div>
  }
  if (isBindingValue(src)) {
    return <div className="studio-image-placeholder">{src}</div>
  }
  if (/^(https?:|data:image|\/assets\/)/.test(src)) {
    return <img className="studio-image" src={src} alt={alt} draggable={false} />
  }
  // A local file path is not allowed: show a placeholder instead of breaking.
  return <div className="studio-image-placeholder">Image must be an assets-library URL or @ field</div>
}
