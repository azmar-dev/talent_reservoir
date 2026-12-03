/** Only same-app paths are followed after sign-in (no open redirects). */
export function safeRedirect(target: string | undefined): string {
  if (!target || !target.startsWith("/") || target.startsWith("//")) return "/";
  // No backslashes, control characters or encoded slashes that a URL parser might turn into "//host".
  if (/[\\\u0000-\u001f\u007f]|%2f|%5c/i.test(target)) return "/";
  return target;
}
