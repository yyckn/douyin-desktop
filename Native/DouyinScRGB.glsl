//!HOOK OUTPUT
//!BIND HOOKED
//!DESC Linear scRGB for DXGI
// mpv's "gpu" renderer encodes linear light as nits / 10000.
// DXGI scRGB encodes it as nits / 80. Preserve alpha and values above 1.
vec4 hook() {
    return HOOKED_tex(HOOKED_pos) * vec4(125.0, 125.0, 125.0, 1.0);
}
