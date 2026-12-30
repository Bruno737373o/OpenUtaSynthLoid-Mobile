//! Core data structures shared by the freev7 engine (OpenV7 types).

#[derive(Clone, Debug, Default)]
pub struct Phoneme {
    pub start: f64,
    pub end: f64,
    pub name: String,
    pub pitch: f32,
    pub note_start: bool,
    pub nucleus: bool,
    pub cls: i32,
    pub note: i32,
}

impl Phoneme {
    pub fn new(
        start: f64,
        end: f64,
        name: impl Into<String>,
        pitch: f32,
        note_start: bool,
        nucleus: bool,
        cls: i32,
        note: i32,
    ) -> Self {
        Self {
            start,
            end,
            name: name.into(),
            pitch,
            note_start,
            nucleus,
            cls,
            note,
        }
    }

    #[inline]
    pub fn duration(&self) -> f64 {
        self.end - self.start
    }
}

/// VOCALOID AI note parameters (all default to 0.5 = neutral).
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct AiNoteExpression {
    pub pitch_fine: f32,
    pub pitch_drift_start: f32,
    pub pitch_drift_end: f32,
    pub pitch_scaling_center: f32,
    pub pitch_scaling_origin: f32,
    pub pitch_transition_start: f32,
    pub pitch_transition_end: f32,
    pub amplitude_whole: f32,
    pub amplitude_start: f32,
    pub amplitude_end: f32,
    pub vibrato_leading_depth: f32,
    pub vibrato_following_depth: f32,
}

impl Default for AiNoteExpression {
    fn default() -> Self {
        Self {
            pitch_fine: 0.5,
            pitch_drift_start: 0.5,
            pitch_drift_end: 0.5,
            pitch_scaling_center: 0.5,
            pitch_scaling_origin: 0.5,
            pitch_transition_start: 0.5,
            pitch_transition_end: 0.5,
            amplitude_whole: 0.5,
            amplitude_start: 0.5,
            amplitude_end: 0.5,
            vibrato_leading_depth: 0.5,
            vibrato_following_depth: 0.5,
        }
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum AiParam {
    PitchFine,
    PitchDriftStart,
    PitchDriftEnd,
    PitchScalingCenter,
    PitchScalingOrigin,
    PitchTransitionStart,
    PitchTransitionEnd,
    AmplitudeWhole,
    AmplitudeStart,
    AmplitudeEnd,
    VibratoLeadingDepth,
    VibratoFollowingDepth,
}

pub const AI_PARAM_NAMES: [(&str, AiParam); 12] = [
    ("pitchFine", AiParam::PitchFine),
    ("pitchDriftStart", AiParam::PitchDriftStart),
    ("pitchDriftEnd", AiParam::PitchDriftEnd),
    ("pitchScalingCenter", AiParam::PitchScalingCenter),
    ("pitchScalingOrigin", AiParam::PitchScalingOrigin),
    ("pitchTransitionStart", AiParam::PitchTransitionStart),
    ("pitchTransitionEnd", AiParam::PitchTransitionEnd),
    ("amplitudeWhole", AiParam::AmplitudeWhole),
    ("amplitudeStart", AiParam::AmplitudeStart),
    ("amplitudeEnd", AiParam::AmplitudeEnd),
    ("vibratoLeadingDepth", AiParam::VibratoLeadingDepth),
    ("vibratoFollowingDepth", AiParam::VibratoFollowingDepth),
];

impl AiNoteExpression {
    pub fn get(&self, param: AiParam) -> f32 {
        match param {
            AiParam::PitchFine => self.pitch_fine,
            AiParam::PitchDriftStart => self.pitch_drift_start,
            AiParam::PitchDriftEnd => self.pitch_drift_end,
            AiParam::PitchScalingCenter => self.pitch_scaling_center,
            AiParam::PitchScalingOrigin => self.pitch_scaling_origin,
            AiParam::PitchTransitionStart => self.pitch_transition_start,
            AiParam::PitchTransitionEnd => self.pitch_transition_end,
            AiParam::AmplitudeWhole => self.amplitude_whole,
            AiParam::AmplitudeStart => self.amplitude_start,
            AiParam::AmplitudeEnd => self.amplitude_end,
            AiParam::VibratoLeadingDepth => self.vibrato_leading_depth,
            AiParam::VibratoFollowingDepth => self.vibrato_following_depth,
        }
    }

    pub fn get_mut(&mut self, param: AiParam) -> &mut f32 {
        match param {
            AiParam::PitchFine => &mut self.pitch_fine,
            AiParam::PitchDriftStart => &mut self.pitch_drift_start,
            AiParam::PitchDriftEnd => &mut self.pitch_drift_end,
            AiParam::PitchScalingCenter => &mut self.pitch_scaling_center,
            AiParam::PitchScalingOrigin => &mut self.pitch_scaling_origin,
            AiParam::PitchTransitionStart => &mut self.pitch_transition_start,
            AiParam::PitchTransitionEnd => &mut self.pitch_transition_end,
            AiParam::AmplitudeWhole => &mut self.amplitude_whole,
            AiParam::AmplitudeStart => &mut self.amplitude_start,
            AiParam::AmplitudeEnd => &mut self.amplitude_end,
            AiParam::VibratoLeadingDepth => &mut self.vibrato_leading_depth,
            AiParam::VibratoFollowingDepth => &mut self.vibrato_following_depth,
        }
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct NoteVibrato {
    pub depth: i32,
    pub rate: i32,
    pub begin_rate: i32,
    pub ai: bool,
    pub untouched: bool,
}

impl Default for NoteVibrato {
    fn default() -> Self {
        Self {
            depth: 64,
            rate: 64,
            begin_rate: 33,
            ai: true,
            untouched: true,
        }
    }
}

#[derive(Clone, Debug)]
pub struct Note {
    pub start: f64,
    pub end: f64,
    pub pitch: Option<f32>,
    pub phonemes: Vec<String>,
    pub meter: i32,
    pub position: f32,
    pub flag: bool,
    pub language: i32,
    pub phoneme_ticks: Option<Vec<Option<i32>>>,
    pub pitch_offset: f32,
    pub expression: AiNoteExpression,
    pub vibrato: NoteVibrato,
}

impl Default for Note {
    fn default() -> Self {
        Self {
            start: 0.0,
            end: 0.0,
            pitch: None,
            phonemes: Vec::new(),
            meter: 4,
            position: 0.0,
            flag: false,
            language: 0,
            phoneme_ticks: None,
            pitch_offset: 0.0,
            expression: AiNoteExpression::default(),
            vibrato: NoteVibrato::default(),
        }
    }
}

impl Note {
    #[inline]
    pub fn rest(&self) -> bool {
        self.pitch.is_none()
    }
}

#[derive(Clone, Debug, Default)]
pub struct PitchEdit {
    pub ticks: Vec<i64>,
    pub midi_cents: Vec<f32>,
    pub tick_seconds: f64,
    pub origin_seconds: f64,
}

#[derive(Clone, Debug, Default)]
pub struct Controls {
    pub expression: Option<Vec<i32>>,
    pub dynamics: Option<Vec<i32>>,
    pub air: Option<Vec<i32>>,
    pub character: Option<Vec<i32>>,
}

fn curve_at(curve: &Option<Vec<i32>>, frame: i32, fallback: i32) -> i32 {
    match curve {
        Some(values) if !values.is_empty() => values[frame.clamp(0, values.len() as i32 - 1) as usize],
        _ => fallback,
    }
}

impl Controls {
    pub fn expression_at(&self, frame: i32) -> i32 {
        curve_at(&self.expression, frame, 50)
    }
    pub fn dynamics_at(&self, frame: i32) -> i32 {
        curve_at(&self.dynamics, frame, 64)
    }
    pub fn air_at(&self, frame: i32) -> i32 {
        curve_at(&self.air, frame, 0)
    }
    pub fn character_at(&self, frame: i32) -> i32 {
        curve_at(&self.character, frame, 0)
    }
}

#[derive(Clone, Copy, Debug, Default)]
pub struct TimeSpan {
    pub start: f64,
    pub end: f64,
}
