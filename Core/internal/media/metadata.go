package media

import "math"

// LoudnessMeta is what is known of a stream's loudness before it plays: from
// the service's metadata or from measuring its first decoded audio.
type LoudnessMeta struct {
	Valid bool
	LUFS  float64 // integrated loudness, e.g. -14.0, -7.5
	Peak  float64 // linear sample or true peak in (0, 2]; 0 means unknown
}

// NewLoudnessMeta validates measured values: a loudness outside [-60, 0] LUFS
// is not trusted, and a peak that is not positive is unknown.
func NewLoudnessMeta(lufs, peak float64) LoudnessMeta {
	if math.IsNaN(lufs) || lufs < -60 || lufs > 0 {
		return LoudnessMeta{}
	}
	if math.IsNaN(peak) || peak <= 0 {
		peak = 0
	}
	return LoudnessMeta{Valid: true, LUFS: lufs, Peak: min(peak, 2.0)}
}
