// API client for MuseEngine. The API stays at /api (proxied to
// http://localhost:5000 in dev by vite.config.ts). No new routes are
// invented here: every call below matches an endpoint that exists in
// this copy (Modules 1–8). Where the backend has no list endpoint
// (list permission sets, list users), the screens say so plainly
// instead of inventing data.
import type { DesignDiagnostic } from './studio/design-model'

const TOKEN_KEY = 'museengine_token'

export function getToken(): string | null {
  return localStorage.getItem(TOKEN_KEY)
}
export function setToken(token: string): void {
  localStorage.setItem(TOKEN_KEY, token)
}
export function clearToken(): void {
  localStorage.removeItem(TOKEN_KEY)
}

export class ApiError extends Error {
  status: number
  constructor(status: number, message: string) {
    super(message)
    this.status = status
  }
}

async function readError(res: Response): Promise<string> {
  try {
    const data = await res.json()
    if (typeof data?.error === 'string' && data.error) return data.error
  } catch {
    /* fall through */
  }
  return `Request failed (${res.status})`
}

export async function api<T>(path: string, init?: RequestInit): Promise<T> {
  const token = getToken()
  const res = await fetch(path, {
    ...init,
    headers: {
      'Content-Type': 'application/json',
      ...(token ? { Authorization: `Bearer ${token}` } : {}),
      ...(init?.headers ?? {}),
    },
  })
  if (!res.ok) throw new ApiError(res.status, await readError(res))
  if (res.status === 204) return undefined as T
  return (await res.json()) as T
}

export interface LoginStep2Result {
  token: string
  tenantId: string
  userId: string
  expiresAt: string
}

export async function loginStep1(email: string): Promise<string> {
  const data = await api<{ nextStep: string }>('/api/login/step1', {
    method: 'POST',
    body: JSON.stringify({ email }),
  })
  return data.nextStep
}

export async function loginStep2(email: string, password: string): Promise<LoginStep2Result> {
  const data = await api<LoginStep2Result>('/api/login/step2', {
    method: 'POST',
    body: JSON.stringify({ email, password }),
  })
  setToken(data.token)
  return data
}

export async function changePassword(email: string, currentPassword: string, newPassword: string): Promise<void> {
  await api('/api/login/change-password', {
    method: 'POST',
    body: JSON.stringify({ email, currentPassword, newPassword }),
  })
}

export async function logout(): Promise<void> {
  try {
    await api('/api/login/logout', { method: 'POST' })
  } catch {
    /* token may already be expired; clearing it locally is enough */
  }
  clearToken()
}

export interface Me {
  tenantId: string
  userId: string
  audience: string
  expiresAt: string
}
export const getMe = () => api<Me>('/api/me')
export const getHealth = () => api<{ status: string; time: string }>('/health')

export interface EffectivePermissions {
  tenantId: string
  userId: string
  version: number
  objects: Record<string, { read: boolean; create: boolean; edit: boolean; delete: boolean; viewAll: boolean; modifyAll: boolean }>
  fields: Record<string, { read: boolean; edit: boolean }>
  system: string[]
  apps: Record<string, string[]>
}
export const getMyPermissions = () => api<EffectivePermissions>('/api/security/me/permissions')

export interface Role {
  id: string
  parentRoleId: string | null
  name: string
  description: string
}
export const getRoles = () => api<Role[]>('/api/security/roles')
export const createRole = (name: string, description: string, parentRoleId: string | null) =>
  api<{ id: string }>('/api/security/roles', {
    method: 'POST',
    body: JSON.stringify({ name, description, parentRoleId }),
  })
export const createPermissionSet = (name: string, description: string, isBaseProfile: boolean) =>
  api<{ id: string }>('/api/security/permission-sets', {
    method: 'POST',
    body: JSON.stringify({ name, description, isBaseProfile }),
  })
export const assignPermissionSet = (permissionSetId: string, userId: string) =>
  api(`/api/security/permission-sets/${permissionSetId}/assign`, {
    method: 'POST',
    body: JSON.stringify({ userId }),
  })
export const setObjectPermissions = (
  permissionSetId: string,
  objectApiName: string,
  perms: { read: boolean; create: boolean; edit: boolean; delete: boolean; viewAll: boolean; modifyAll: boolean },
) =>
  api(`/api/security/permission-sets/${permissionSetId}/objects/${objectApiName}`, {
    method: 'PUT',
    body: JSON.stringify(perms),
  })
export const setFieldPermissions = (permissionSetId: string, objectApiName: string, fieldApiName: string, read: boolean, edit: boolean) =>
  api(`/api/security/permission-sets/${permissionSetId}/objects/${objectApiName}/fields/${fieldApiName}`, {
    method: 'PUT',
    body: JSON.stringify({ read, edit }),
  })
export const setSystemPermission = (permissionSetId: string, systemPermission: string, granted: boolean) =>
  api(`/api/security/permission-sets/${permissionSetId}/system/${systemPermission}`, {
    method: 'PUT',
    body: JSON.stringify({ granted }),
  })
export const setUserRole = (userId: string, roleId: string | null) =>
  api(`/api/security/users/${userId}/role`, {
    method: 'PUT',
    body: JSON.stringify({ roleId }),
  })
export const getLandingApp = () => api<{ landingAppId: string | null }>('/api/security/me/landing-app')
export const setLandingApp = (landingAppId: string | null) =>
  api('/api/security/me/landing-app', {
    method: 'PUT',
    body: JSON.stringify({ landingAppId }),
  })

export interface Obj {
  id: string
  apiName: string
  label: string
  isSystem: boolean
  isDeletable: boolean
  nameFieldId: string | null
}
export const listObjects = () => api<Obj[]>('/api/objects')
export const createObject = (label: string) =>
  api<Obj>('/api/objects', { method: 'POST', body: JSON.stringify({ label }) })
export const deleteObject = (apiName: string) =>
  api(`/api/objects/${apiName}`, { method: 'DELETE' })

export interface FieldDef {
  id: string
  apiName: string
  label: string
  type: string
  storageKey: string
  required: boolean
  unique: boolean
  indexed: boolean
  lookupObjectId: string | null
  picklistValues: string[] | null
  secret: boolean
}
export const listFields = (apiName: string) => api<FieldDef[]>(`/api/objects/${apiName}/fields`)
export const createField = (
  apiName: string,
  body: { label: string; type: string; required: boolean; unique: boolean; indexed: boolean; picklistValues?: string[]; secret: boolean },
) =>
  api<FieldDef>(`/api/objects/${apiName}/fields`, {
    method: 'POST',
    body: JSON.stringify({ ...body, lookupObject: null }),
  })
export const renameField = (apiName: string, fieldApiName: string, label: string) =>
  api<FieldDef>(`/api/objects/${apiName}/fields/${fieldApiName}`, {
    method: 'PUT',
    body: JSON.stringify({ label }),
  })
export const deleteField = (apiName: string, fieldApiName: string) =>
  api(`/api/objects/${apiName}/fields/${fieldApiName}`, { method: 'DELETE' })

export interface FieldSet {
  id: string
  apiName: string
  label: string
  fields: FieldDef[]
}
export const listFieldSets = (apiName: string) => api<FieldSet[]>(`/api/objects/${apiName}/field-sets`)
export const createFieldSet = (apiName: string, label: string) =>
  api<FieldSet>(`/api/objects/${apiName}/field-sets`, {
    method: 'POST',
    body: JSON.stringify({ label }),
  })

export interface RecordItem {
  id: string
  objectApiName: string
  name: string
  ownerId: string | null
  values: Record<string, unknown>
  createdAt: string
  updatedAt: string
}
export const listRecords = (apiName: string) =>
  api<{ total: number; page: number; pageSize: number; records: RecordItem[] }>(`/api/objects/${apiName}/records`)
export const createRecord = (apiName: string, values: Record<string, unknown>) =>
  api<RecordItem>(`/api/objects/${apiName}/records`, {
    method: 'POST',
    body: JSON.stringify(values),
  })
export const deleteRecord = (apiName: string, recordId: string) =>
  api(`/api/objects/${apiName}/records/${recordId}`, { method: 'DELETE' })

export const FIELD_TYPES = [
  'text',
  'textarea',
  'email',
  'phone',
  'url',
  'number',
  'currency',
  'percent',
  'date',
  'datetime',
  'boolean',
  'picklist',
  'lookup',
  'secret',
] as const

export const SYSTEM_PERMISSIONS = [
  'manage_users',
  'manage_roles',
  'manage_apps',
  'publish_apps',
  'manage_store',
  'manage_objects',
  'manage_credentials',
  'manage_company_setting',
  'manage_tenants',
  'superadmin',
] as const

// App Studio (Module 3): compile one event's VB6-style code on the
// server and get back the same DesignDiagnostic list Publish uses.
// The editor calls this debounced; it never blocks Save.
export const compileStudioCode = (appId: string, componentId: string, event: string, code: string, declarations?: string) =>
  api<{ diagnostics: DesignDiagnostic[] }>('/api/studio/compile', {
    method: 'POST',
    body: JSON.stringify({ appId, componentId, event, code, ...(declarations ? { declarations } : {}) }),
  })

// App Studio (Module 3): resolve one @ path, e.g. @sale.item.categoryname.
// Used by the published-app runtime helper resolveData.
export const resolveStudioPath = (path: string, recordId?: string) =>
  api<{ path: string; value: unknown }>('/api/studio/resolve', {
    method: 'POST',
    body: JSON.stringify({ path, recordId }),
  })

// ---------------------------------------------------------------
// Tenants — Module: Superadmin (platform superadmin only).
// GET /api/admin/tenants lists every tenant (no superadmin email in
// the list — GET one tenant for that). There is NO edit/rename
// endpoint, so the client never pretends to edit a tenant.
// ---------------------------------------------------------------
export interface Tenant {
  id: string
  name: string
  slug: string
  platformEmail: string | null
  status: string
  plan: string | null
  isPlatform: boolean
  createdAt: string
}
export interface TenantDetail extends Tenant {
  superadminEmail: string | null
}
export const listTenants = () => api<Tenant[]>('/api/admin/tenants')
export const getTenant = (id: string) => api<TenantDetail>(`/api/admin/tenants/${id}`)
export const createTenant = (name: string, plan?: string, adminEmail?: string) =>
  api<{ id: string; name: string; slug: string; platformEmail: string | null; status: string; superadminEmail: string | null; temporaryPassword: string | null; mustChangePassword: boolean }>('/api/admin/tenants', {
    method: 'POST',
    body: JSON.stringify({ name, plan: plan || null, adminEmail: adminEmail || null }),
  })
export const deleteTenant = (id: string) =>
  api<{ deleted: boolean }>(`/api/admin/tenants/${id}`, { method: 'DELETE' })
export const resetTenantSuperadminPassword = (id: string, newPassword?: string) =>
  api<{ reset: boolean; email: string; temporaryPassword: string | null; mustChangePassword: boolean }>(
    `/api/admin/tenants/${id}/superadmin/reset-password`,
    { method: 'POST', body: JSON.stringify({ newPassword: newPassword || null }) },
  )

// ---------------------------------------------------------------
// App Store — Module 5. Packages are the global listings; apps are
// this tenant's installed copies. Versions: version 0 is protected.
// ---------------------------------------------------------------
export interface StorePackage {
  id: string
  name: string
  label: string
  description: string
  publisherTenantId: string
  publisherName: string | null
  isListed: boolean
  createdAt: string
}
export interface StoreAppVersion {
  id: string
  versionNo: number
  isProtected: boolean
  createdBy: string | null
  createdAt: string
}
export interface TenantApp {
  id: string
  name: string
  label: string
  publisherTenantId: string
  sourcePackageId: string | null
  sourcePackageVersion: number | null
  isLive: boolean
  landingPage: string | null
  tokenLifetimeSeconds: number | null
  createdAt: string
}
export const listPackages = () => api<StorePackage[]>('/api/store/packages')
export const getPackage = (id: string) =>
  api<{ package: StorePackage; versions: StoreAppVersion[] }>(`/api/store/packages/${id}`)
export const publishPackage = (name: string, label: string, description: string, definition: unknown) =>
  api<{ packageId: string; versionNo: number }>('/api/store/packages', {
    method: 'POST',
    body: JSON.stringify({ name, label, description, definition }),
  })
export const unlistPackage = (id: string) =>
  api<{ unlisted: boolean }>(`/api/store/packages/${id}/unlist`, { method: 'POST' })
export const installPackage = (id: string, versionNo?: number) =>
  api<{
    app: TenantApp
    installedVersionNo: number
    isNewApp: boolean
    objectsUpserted: number
    fieldsUpserted: number
    recordsUpserted: number
    recordsUpdated: number
  }>(`/api/store/packages/${id}/install`, {
    method: 'POST',
    body: JSON.stringify({ versionNo: versionNo ?? null }),
  })
export const listTenantApps = () => api<TenantApp[]>('/api/store/apps')
export const listAppVersions = (appId: string) =>
  api<StoreAppVersion[]>(`/api/store/apps/${appId}/versions`)
export const deleteAppVersion = (appId: string, versionNo: number) =>
  api<{ deleted: boolean }>(`/api/store/apps/${appId}/versions/${versionNo}`, { method: 'DELETE' })

// ---------------------------------------------------------------
// Company Setting — Module 6 (@tenant). Values are keyed by field
// API name: name, tax_number, plus any custom field. tenant_id can
// never be changed. Custom fields are added through the Object
// Manager (POST /api/objects/tenant/fields).
// ---------------------------------------------------------------
export interface TenantFieldInfo {
  id: string
  apiName: string
  label: string
  type: string
  required: boolean
  secret: boolean
  atPath: string
}
export interface CompanySetting {
  recordId: string | null
  tenantId: string
  name: string | null
  taxNumber: string | null
  values: Record<string, unknown>
  fields: TenantFieldInfo[]
}
export const getCompanySetting = () => api<CompanySetting>('/api/company-setting/')
export const updateCompanySetting = (values: Record<string, unknown>) =>
  api<CompanySetting>('/api/company-setting/', { method: 'PUT', body: JSON.stringify(values) })
export const listCompanyFields = () => api<TenantFieldInfo[]>('/api/company-setting/fields')

// ---------------------------------------------------------------
// App Switcher — Module 7. The list only ever shows apps this user
// may open. Launch opens the app's own URL.
// ---------------------------------------------------------------
export interface SwitcherApp {
  id: string
  slug: string
  label: string
  description: string | null
  source: string
  landingPage: string | null
  url: string
  isLandingApp: boolean
}
export const listSwitcherApps = () => api<SwitcherApp[]>('/api/apps')
export const getLaunchTarget = (appId: string) =>
  api<{ appId: string; slug: string; label: string; url: string; landingPage: string | null }>(`/api/apps/${appId}/launch`)
export const getSwitcherLanding = () =>
  api<{ landingApp: { appId: string; slug: string; label: string; url: string; landingPage: string | null } | null; fallback: string; setupUrl: string }>('/api/apps/landing')

// ---------------------------------------------------------------
// Named Credentials — Module 8 (@credential). Secret VALUES are
// never returned by any endpoint — only secret names. The client
// only ever shows masked values.
// ---------------------------------------------------------------
export interface NamedCredential {
  id: string
  apiName: string
  label: string
  authType: string
  endpointUrl: string
  tokenUrl: string | null
  authorizationUrl: string | null
  scopes: string | null
  apiKeyHeader: string | null
  isSystem: boolean
  isDeletable: boolean
  secretNames: string[]
  createdAt: string
  updatedAt: string
}
export interface CredentialSecret {
  name: string
  keyId: string | null
  updatedAt: string | null
}
export interface CredentialUsage {
  consumerType: string
  consumerId: string
  consumerVersion: number
  consumerLabel: string
}
export const CREDENTIAL_AUTH_TYPES = [
  'oauth2_authorization_code',
  'oauth2_client_credentials',
  'api_key',
  'basic',
  'bearer',
] as const
export const listCredentials = () => api<NamedCredential[]>('/api/named-credentials/')
export const getCredential = (apiName: string) => api<NamedCredential>(`/api/named-credentials/${apiName}`)
export const createCredential = (body: { label: string; authType: string; endpointUrl: string; tokenUrl?: string; authorizationUrl?: string; scopes?: string; apiKeyHeader?: string }) =>
  api<NamedCredential>('/api/named-credentials/', {
    method: 'POST',
    body: JSON.stringify({ ...body, tokenUrl: body.tokenUrl || null, authorizationUrl: body.authorizationUrl || null, scopes: body.scopes || null, apiKeyHeader: body.apiKeyHeader || null }),
  })
export const updateCredential = (apiName: string, body: { label: string; endpointUrl: string; tokenUrl?: string; authorizationUrl?: string; scopes?: string; apiKeyHeader?: string }) =>
  api<NamedCredential>(`/api/named-credentials/${apiName}`, {
    method: 'PUT',
    body: JSON.stringify({ ...body, tokenUrl: body.tokenUrl || null, authorizationUrl: body.authorizationUrl || null, scopes: body.scopes || null, apiKeyHeader: body.apiKeyHeader || null }),
  })
export const deleteCredential = (apiName: string) =>
  api<{ deleted: boolean }>(`/api/named-credentials/${apiName}`, { method: 'DELETE' })
export const listCredentialSecrets = (apiName: string) =>
  api<CredentialSecret[]>(`/api/named-credentials/${apiName}/secrets`)
export const setCredentialSecret = (apiName: string, name: string, value: string) =>
  api<{ saved: boolean; name: string }>(`/api/named-credentials/${apiName}/secrets`, {
    method: 'POST',
    body: JSON.stringify({ name, value }),
  })
export const deleteCredentialSecret = (apiName: string, name: string) =>
  api<{ deleted: boolean }>(`/api/named-credentials/${apiName}/secrets/${name}`, { method: 'DELETE' })
export const getCredentialUsage = (apiName: string) =>
  api<CredentialUsage[]>(`/api/named-credentials/${apiName}/usage`)

// ---------------------------------------------------------------
// App Studio apps — Module 3 (list only; the builder itself lives
// at /studio). A version's `design` is the definition object that
// Publish Global sends to the App Store.
// ---------------------------------------------------------------
export interface StudioApp {
  id: string
  name: string
  slug: string
  label: string
  landingPageId: string | null
  tokenLifetimeHours: number | null
  isLive: boolean
  createdAt: string
}
export interface StudioVersion {
  id: string
  appId: string
  version: number
  isProtected: boolean
  status: string
  design: unknown
  createdBy: string | null
  createdAt: string
}
export const listStudioApps = () => api<StudioApp[]>('/api/studio/apps')
export const listStudioVersions = (appId: string) => api<StudioVersion[]>(`/api/studio/apps/${appId}/versions`)
export const getStudioVersion = (appId: string, versionNo: number) =>
  api<StudioVersion>(`/api/studio/apps/${appId}/versions/${versionNo}`)

// App permissions on a permission set (Module 4). The permission
// name comes from the app's own custom permissions in App Studio.
export const setAppPermission = (permissionSetId: string, appId: string, permissionName: string, granted: boolean) =>
  api(`/api/security/permission-sets/${permissionSetId}/apps/${appId}/${permissionName}`, {
    method: 'PUT',
    body: JSON.stringify({ granted }),
  })
