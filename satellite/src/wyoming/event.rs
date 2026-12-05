use serde_json::{json, Map, Value};

pub const PROTOCOL_VERSION: &str = "1.8"; // matches the hub's WyomingWriter

#[derive(Debug, Clone)]
pub struct WyomingEvent {
    pub event_type: String,
    pub data: Option<Value>,
    pub payload: Vec<u8>,
}

impl WyomingEvent {
    /// A no-data event (e.g. "run-satellite"). run-pipeline no longer uses this constructor
    /// now that it always carries a `source`/wake-metadata payload (see start_turn).
    #[allow(dead_code)] // test-only convenience; production events all carry data now
    pub fn new(event_type: &str) -> Self {
        Self { event_type: event_type.to_string(), data: None, payload: Vec::new() }
    }
    pub fn with_data(event_type: &str, data: Value) -> Self {
        Self { event_type: event_type.to_string(), data: Some(data), payload: Vec::new() }
    }
    pub fn audio_chunk(rate: i64, width: i64, channels: i64, payload: Vec<u8>) -> Self {
        Self {
            event_type: "audio-chunk".to_string(),
            data: Some(json!({ "rate": rate, "width": width, "channels": channels })),
            payload,
        }
    }
    /// The event's `data` as a JSON object map (cloned).
    /// Returns an empty map when `data` is `None` or not a JSON object.
    pub fn data_obj(&self) -> Map<String, Value> {
        match &self.data {
            Some(Value::Object(m)) => m.clone(),
            _ => Map::new(),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    // The alert routing field on audio-start landed in 1.5, the listening-started event in
    // 1.6, the measured `room_rms` on run-pipeline in 1.7, the `speaker-volume` event in 1.8;
    // the constant is documented as ONE number shared with the hub's WyomingWriter.ProtocolVersion,
    // so it moves with the wire.
    #[test]
    fn protocol_version_is_1_8() {
        assert_eq!(PROTOCOL_VERSION, "1.8");
    }
}
