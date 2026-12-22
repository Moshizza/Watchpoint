// @wp/crypto (SCR §5): SHA-256 and HMAC-SHA-256 computed by the host; results are lowercase hex strings.
const crypto = import.meta.wp;
export const sha256 = crypto.sha256;
export const hmacSha256 = crypto.hmacSha256;
