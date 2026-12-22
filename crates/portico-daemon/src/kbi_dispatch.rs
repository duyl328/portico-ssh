use std::sync::Arc;

use portico_core::CoreError;
use portico_protocol::KbiChallengeReply;
use serde::Deserialize;
use serde_json::{Value, json};
use uuid::Uuid;

use crate::state::DaemonState;

/// Handles dynamic SSH `keyboard-interactive` 2FA/OTP challenge-response RPCs:
/// - `kbi.list` (and legacy/CLI alias `auth.kbi_list`)
/// - `kbi.respond` (and legacy/CLI alias `auth.kbi_reply`)
/// - `kbi.cancel`
///
/// Secret response values are forwarded directly to the in-memory `KbiChallengeBroker` and are
/// never logged or echoed back in RPC responses.
pub async fn dispatch(
    state: &Arc<DaemonState>,
    method: &str,
    params: Value,
) -> Result<Value, CoreError> {
    match method {
        "kbi.list" | "auth.kbi_list" => {
            let challenges = state.kbi_broker.list();
            Ok(serde_json::to_value(challenges)?)
        }
        "kbi.respond" | "auth.kbi_reply" => {
            let reply: KbiChallengeReply = parse_params(params)?;
            let challenge_id = reply.challenge_id;
            if reply.cancelled {
                state.kbi_broker.cancel(challenge_id)?;
                Ok(json!({
                    "ok": true,
                    "accepted": true,
                    "cancelled": true,
                    "challenge_id": challenge_id,
                }))
            } else {
                state.kbi_broker.respond(challenge_id, reply.responses)?;
                Ok(json!({
                    "ok": true,
                    "accepted": true,
                    "cancelled": false,
                    "challenge_id": challenge_id,
                }))
            }
        }
        "kbi.cancel" => {
            #[derive(Deserialize)]
            struct Params {
                challenge_id: Uuid,
            }
            let p: Params = parse_params(params)?;
            state.kbi_broker.cancel(p.challenge_id)?;
            Ok(json!({
                "ok": true,
                "cancelled": true,
                "challenge_id": p.challenge_id,
            }))
        }
        _ => Err(CoreError::InvalidInput(format!("unknown kbi method '{method}'"))),
    }
}

fn parse_params<T: for<'de> Deserialize<'de>>(params: Value) -> Result<T, CoreError> {
    serde_json::from_value(params).map_err(|e| CoreError::InvalidInput(format!("invalid params: {e}")))
}
