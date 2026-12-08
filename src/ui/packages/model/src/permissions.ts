/** Whether a permission code belongs to configuration (`config.*` or the wildcard); configuration needs the desktop client. */
export function isConfigurationPermission(code: string): boolean {
  return code === '*' || code.startsWith('config.');
}
