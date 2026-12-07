# S05 runtime option migration evidence

Commit `5c2808d` records the prior `MaxDegreeOfParallelism` fallback and
conflict behavior and both adaptive timing aliases. All 14 characterization
cases passed before removal.

The ordering inventory found source use in option declaration, validation and
snapshot materialization. Runtime admission and emission did not use the flag.
GitHub code search for `PipelineOrderingMode` returned only this repository's
indexed implementation, historical baseline metadata, docs and tests. The
migration tests verify sequential output with `MaxConcurrency = 1`.

The Hosting test project exercises application-owned strict configuration
binding with JSON, environment variables, numeric enum values and programmatic
options. It rejects each retired key even when the replacement key is present.
The Core dependency graph stays independent of the configuration binder.

All 1,558 Core tests and 110 Hosting tests passed in Release. The adaptive
snapshot and controller tests still exercise the canonical timing values.
ApiCompat identified the removed ordering type and eight retired property
accessors. Each difference has an exact baseline suppression. The options
changes do not carry a per-item performance claim.
