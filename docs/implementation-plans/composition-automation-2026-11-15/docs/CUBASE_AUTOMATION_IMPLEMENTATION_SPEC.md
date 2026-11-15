# Cubase MCP 작곡 자동화 구현 명세

기준일: 2026-11-15 KST
기준 저장소: muhwagwa0112/cubase-complete-mcp
기준 커밋: f3f88b003767df6eb056221d9731ff4870a0db22
문서 리비전: 2
설계 검수: 음악 품질·자동화·안정성 모두 PASS_IMPLEMENTATION_SPEC. 실제 실행은 pending_live.
현재 상태: 구현 전 수정 명세. 제품 소스 수정, 빌드, 테스트, Cubase 실행은 수행하지 않았다. 이번 게시 범위는 구현 준비 자료다.

## 1. 목표와 완료의 의미

목표는 작곡 의도를 지속적인 음악 문서로 표현하고, 부분 수정, Cubase 반영, 악기·표현·라우팅·믹싱, 오디오 확인, 프로젝트·음원 저장까지 연결하는 것이다. 기존 코드에 존재하는 MIDI 작성, target handle, 변경 직렬화, 실행 journal, 결과 관측을 기반으로 확장한다.

이 명세의 완료는 식별한 문제별 수정 위치, 데이터 소유권, 입력·출력, 실패 상태, 적용 순서, 필요한 최소 확인이 정해졌다는 의미다. 실제 구현 완료, 실제 Cubase 자동화 성공, 예술적 완성도 판정과 구분한다.

구현 목표를 두 실행 프로필로 구체화한다.

- Managed composition: 이 서버가 관리하는 MIDI 문서와 Cubase 트랙을 작업의 원본으로 삼아 재생성·부분 수정·재개한다. 지원되는 템플릿/악기/라우팅 어댑터가 준비된 환경에서 자동 완주한다.
- Existing project adoption: 기존 프로젝트의 MIDI와 악기·라우팅 상태를 관측하여 관리 문서로 가져오고, 식별 가능한 범위부터 수정한다. 기존 타임라인과 플러그인의 임의 상태를 읽을 수 없는 경우에는 정확히 해당 능력을 미지원 또는 미검증으로 남긴다.

기존 .cpr를 임의로 파싱·패치하거나, 문서에 없는 Cubase 노트 CRUD API를 가정하지 않는다. 새 모델/API를 정의한 사실만으로 호스트 기능이 구현됐다고 보고하지 않는다.

### 고정 설계 검수 기준

- 음악 품질: 실제 원인 수정, 시간·메시지 순서·트랙·map 보존, 명시적 경계 정책, 최소 직접 확인 사례.
- 자동화: 단계별 실제 실행 경로, 생성 결과의 후속 입력 연결, 미검증 상태에서 증거 수집 가능, UI·호스트 능력의 정직한 표시.
- 안정성: 문서 멱등성·원자 저장, 승인 범위 보존, 오래된 identity 재사용 금지, unknown 재전송 금지, 출력 충돌 방지.
- 통과 뒤 새 기준을 추가하지 않는다. 후속 검토는 지적된 설계 차단 항목과 그 변경 영향에 한정한다.
- 점수나 반복 횟수로 합격을 만들지 않는다. 구현 명세의 알려진 차단 항목이 없어졌을 때 설계 검수를 종료한다.

## 2. 현재 구현과 유지할 기반

현재 공개 도구는 CubaseTools.cs, 정규화/분류는 OperationPlanner.cs, host mutation은 CubaseController.Pipeline.cs에서 처리한다. MIDI 문서 작성은 MidiComposition.cs, SMF는 StandardMidiFile.cs, import와 project/export는 CubaseController.Workflows.cs, 실제 호스트 driver는 MidiRemoteDriverGenerator.cs에 있다.

유지할 동작:

- broker가 pipe 연결마다 session을 만들고 요청의 session 필드를 덮어쓴다.
- host 변경은 동일 Cubase 인스턴스에서 직렬화한다.
- 외부 dispatch 전에 journal을 flush한다.
- 결과 불명확 상태를 새 operation ID로 우회해 재실행하지 않는다.
- target handle은 session/epoch/수명에 묶는다.
- plugin 할당은 이름이 아닌 실제 loaded UID로 확인한다.
- 일반 raw command와 GUI 조작을 근거 없이 검증 완료로 승격하지 않는다.
- 기존 protocol 2, 기존 session 문서 호출, 기존 batch 계약을 유지한다.

이번에 필요한 보완은 기존 강점을 사용하면서 문서/파일/host effect를 모두 지속적인 작곡 작업에 연결하는 것이다. 진단용 journal의 Redact 결과는 절대경로를 해시로 바꾸고 긴 문자열을 자르므로 재개 원본으로 사용하지 않는다.

## 3. 변경 구조와 공개 계약

### 기존 파일의 역할

| 기존 파일 | 변경할 주요 심볼 | 수정 목적 |
| --- | --- | --- |
| Core/MidiComposition.cs | Execute, Transform, SelectEvents, Quantize, Humanize, ReplaceRange, Load/Save, RenderDocument | 파트 포함 변환, event/part 편집, 원자적 문서 변경 |
| Core/StandardMidiFile.cs | ReadTrack, PendingNote, FinishNote, DecodeMeta, WriteTrack, AddWireEvents, WireEvent | 동시 tick 순서와 map 필드 보존 |
| Core/WorkflowPolicies.cs | MidiImportCausality.Plan/TaggedCopy/Compare, WavFileValidator | 정확한 트랙·음악 정보 비교, 포맷 검증의 의미 분리 |
| Broker/CubaseController.Reads.cs | MixerGetAsync, PluginReadAsync, DirectReadAsync, DocumentOperation | target/object 전달, 문서 멱등 commit 연결 |
| Core/MidiRemoteDriverGenerator.cs | directSnapshot, directGet, directObject, pluginCatalog, pluginSet | 대상 subtree, 페이지 조회, 컬렉션 범위, 슬롯 내용 검사 |
| Broker/CubaseController.Plugins.cs | PluginCatalogAsync, slot read helpers | 컬렉션 인자와 카탈로그 결과 연결 |
| Broker/CubaseController.Workflows.cs | MidiImportAsync, ProjectWorkflowAsync, ObserveExportAsync, PluginAssignAsync | 가져오기 증거, 프로젝트 사본, 명시적 출력 계획 |
| Broker/CubaseController.Planning.cs | PlanMidiImportAsync, PlanProjectAsync, PlanPluginAsync | revision/hash/옵션/범위/출력 대상/슬롯 내용 고정 |
| Broker/CubaseUiAutomation*.cs | import/export/preset/routing adapter entry points | 의미 있는 UI 조작과 결과 관측 |
| Core/ExecutionJournal.cs | Begin/Get/Complete의 내부 owner scope 연결 | durable job scope 지원, 기존 session API 유지 |
| Broker/BrokerPipeService.cs | HandleClientAsync, MonitorIdleAsync | session 유지, active job 반영 |
| Server/CubaseTools.cs | Midi, Plugin, Direct, Project, 신규 Composition | 명시적 추가 인자와 작업 관리 |
| Core/CapabilityRegistry.cs, OperationPlanner.cs | 등록·분류 | 지원 동작/미지원 backend의 일치 |

파일명은 src/CubaseCompleteMcp.* 아래 기존 경로를 뜻한다.

### 신규 파일 제안

- Core/MidiEventLocation.cs, MidiWireOrder.cs, MidiSemanticComparer.cs.
- Core/CompositionWorkspaceStore.cs, CompositionContracts.cs, MusicalTimeMap.cs.
- Core/CompositionJobStore.cs, CompositionJobPlanner.cs, CompositionProfiles.cs.
- Core/AudioSignalAnalyzer.cs.
- Broker/CubaseController.Composition.cs, CompositionJobRunner.cs.
- Broker/CubaseMidiEvidenceExporter.cs, CubaseInstrumentAdapter.cs, CubaseRoutingAdapter.cs, CubaseAutomationAdapter.cs.
- Broker/CubaseExportAdapter.cs.
- 신규 파일은 같은 기존 프로젝트 안에 추가하며 새 NuGet 패키지·서비스·DB·CI는 전제하지 않는다.

### 공개 변경안

기존 도구를 유지하고 하나의 작업 관리 도구 cubase_composition을 추가한다.

- cubase_composition: create_workspace, attach_workspace, get_workspace, plan_run, start_run, get_run, reconcile_run, request_cancel, get_artifact.
- cubase_midi: 기존 actions 유지. workspace 문서 사용 시 workspace_handle, expected_revision을 추가한다. update_events, remove_events, move_part, resize_part, duplicate_part, set_sections, set_performance_profile, compare_project_roundtrip을 추가한다.
- cubase_plugin: list가 target을 존중하도록 수정. collections, collection_index, collection_scope를 추가. profile 적용은 composition runner에서 구체 단계로 실행한다.
- cubase_direct: list_children, list_parameters, object_handle, cursor, page_size를 추가한다.
- cubase_project: 새 방식은 export_profile_id와 explicit range를 받되 기존 export_audio 기본 프로필은 유지한다. template 준비는 composition의 plan에 포함한다.

단순 JSON options에 임의 내부 operation을 넣는 범용 실행기는 만들지 않는다. 각 새 action은 OperationPlanner에서 effect/risk를 명시적으로 분류한다.

공개 API와 저장 schema 변경은 구현 적용 시 별도 변경 단위로 묶는다. 이 문서는 변경안을 준비한 것이며 기존 코드에 적용했다는 뜻이 아니다.

## 4. W01 트랙과 파트의 시간 좌표 및 부분 편집

### 시간 계약

- track.Events.Tick은 문서 절대 tick.
- part.StartTick은 문서 절대 tick.
- part.Events.Tick은 파트 상대 tick.
- part_id 없는 transform은 직속 이벤트와 모든 파트의 이벤트를 포함한다.
- part_id가 있으면 기본 범위·grid는 기존과 같은 part 상대 좌표. time_reference=document를 명시하면 문서 절대 좌표.
- part_id 없는 기본 좌표는 document. part_id 없이 time_reference=part는 INVALID_TIME_REFERENCE.
- 범위는 변환 전 onset 기준 [start_tick, end_tick). 앞에서 시작한 긴 음을 암묵적으로 자르지 않는다.
- 범위는 선택 조건이고 출력 자르기 범위가 아니다. 실제 출력 제한은 문서/파트 경계다.

~~~csharp
internal readonly record struct MidiEventLocation(
    MidiCompositionTrack Track,
    MidiCompositionPart? Part,
    MidiCompositionEvent Event);

IReadOnlyList<MidiEventLocation> SelectEventLocations(
    MidiCompositionTrack track, MidiCompositionPart? selectedPart,
    MidiTimeReference reference, long startTick, long endTick);

long ToReferenceTick(MidiEventLocation location, MidiTimeReference reference);
long ToStoredTick(MidiEventLocation location, MidiTimeReference reference, long tick);
long ClampStartPreservingDuration(MidiEventLocation location, long start, long duration);
~~~

변환 전 선택과 원래 위치를 먼저 고정하고 사본에서 전체 변경을 계산한다. 유효성 확인 후 한 번 commit한다.

humanize는 길이를 유지하며 onset을 part에서는 0..LengthTicks-duration, 직속 이벤트에서는 0..MaximumTick-duration에 제한한다. duration quantize가 파트 전체 길이를 넘으면 TRANSFORM_EXCEEDS_PART로 무변경 실패한다. 경계 보정 ID와 개수를 반환한다. affected_events는 실제 값이 달라진 이벤트 수다.

결정적 난수는 seed+stable event ID+timing/velocity 목적을 SHA-256으로 결합해 얻는다. PerformanceGroupId가 같은 코드의 공통 timing은 group ID 기반으로 한 번 계산한다. 코드에 속하지 않은 이벤트를 추가해도 기존 이벤트의 결과가 바뀌지 않는다.

[M1 반영] 그룹 timing은 각 음을 개별 clamp하지 않는다. 각 멤버의 minDelta=-storedTick, maxDelta=ownerLength-duration-storedTick을 구하고 그룹 전체 구간의 교집합에서 공통 delta를 한 번 제한한다. 직속 이벤트의 ownerLength는 MaximumTick이다. 모든 멤버에 같은 delta를 적용하고 group ID/요청 delta/적용 delta를 반환한다. 기본 group_policy=whole_group이며 범위가 일부 멤버만 포함하면 PARTIAL_PERFORMANCE_GROUP으로 무변경 실패한다. selected_only를 명시한 경우에만 선택 멤버 집합에 적용한다. duration 변환 후 공통 구간이 없으면 TRANSFORM_EXCEEDS_PART이다. velocity는 event ID 기반으로 각각 계산한다. 직접 사례에는 같은 그룹의 경계 음과 여유 있는 음의 상대 onset 보존을 포함한다.

### event와 part 편집

update_events는 event_id와 허용 field patch를 받는다. type/id/소유자를 일반 patch로 바꾸지 않는다. 문서 전체 event ID는 유일해야 한다. imported event ID에는 track ID와 wire sequence를 포함하거나 새로운 고유 ID를 부여한다.

remove_events는 정확한 event ID 목록만 삭제한다. replace_range는 기존 계약을 유지하고 새 typed 범위 편집에서는 event_types와 owner scope를 명시해 CC·tempo를 우연히 삭제하지 않게 한다.

move_part는 StartTick만 이동하며 relative Tick은 유지한다. resize_part는 기존 이벤트가 새 범위를 넘으면 거부한다. 명시적 trim은 별도 파괴적 동작으로만 둔다. duplicate_part는 새 part/event ID를 만들고 variation_of 관계를 기록한다. bulk 중 하나라도 부적합하면 commit하지 않는다.

직접 확인: 직속+두 파트의 transpose, 상대/절대 범위, 파트 끝 humanize, 넘치는 duration 거절, 무관 이벤트 추가 전후 같은 humanize, 특정 코드 음만 수정하면서 동시 CC 보존.

## 5. W02 SMF 순서와 표현 가능한 음악 정보

현재 NoteOn 20, CC/Program/Pitch 30 순서를 단순 반대로 바꾸는 것으로 끝내지 않는다. 수입한 SMF의 RPN/NRPN, bank/program, 기존 noteoff/on의 실제 순서를 보존해야 한다.

### 모델과 writer

schema v2 event에 WireOrder, NoteOffWireOrder, WireOrderProvenance를 추가한다. reader의 sequence를 보존하고 FinishNote가 종료 sequence를 버리지 않게 한다. WireEvent는 Tick, TieOrder, StableSequence로 정렬한다.

- 수입 메시지들의 동일 tick 상대 순서는 보존.
- 신규 생성은 meta → 기존 NoteOff → 초기 상태 묶음 → NoteOn → 해당 음 PolyPressure가 기본.
- bank/program helper는 CC0 → CC32 → Program을 만든다.
- 일반 add_events의 상태 메시지 순서와 RPN/NRPN 묶음을 유지.
- 기존 순서가 있는 tick에 새 메시지를 삽입할 때 기존 메시지의 상대 순서를 바꾸지 않는다. 새 상태는 적용할 새 NoteOn 앞, 새 NoteOn은 해당 종료/초기화 뒤에 삽입한다.
- explicit before/after와 기존 순서 보존이 모순되면 ORDER_CONSTRAINT_CONFLICT로 실패.
- 이동된 note는 시작·종료 tick 양쪽에 재삽입하고 변경하지 않은 메시지의 순서는 보존.
- 이전 schema의 순서 정보가 없으면 한 번 기본 규칙으로 정규화하고 legacy_inferred로 기록. 원본 순서를 복원했다고 표시하지 않는다.

### map·raw event 보존

tempo는 표시 BPM과 별도로 microseconds_per_quarter를 유지한다. 인코딩은 round(60000000/BPM)을 계산한 뒤 1..0xFFFFFF인지 검사한다. 넘는 값은 TEMPO_NOT_SMF_REPRESENTABLE이며 3바이트로 잘라 쓰지 않는다.

time signature는 numerator/denominator와 clocks_per_click, thirtyseconds_per_quarter를 함께 읽고 쓴다. v1에서 이미 손실된 두 필드는 24/8 defaulted로 표시하고 원본 보존 판정을 하지 않는다.

SysEx의 F0/F7 구분과 raw meta payload는 음악적 상태에 영향을 줄 수 있으므로 provenance를 유지한다. byte-identical SMF는 목표가 아니다. running status 표현과 파일 포장 차이는 음악 비교에서 제외하되 제외 항목을 명시한다. 읽기 과정에서 닫히지 않은 음을 자동으로 닫은 경우 repaired_event로 남기며 원본 그대로라는 검증을 금지한다.

직접 확인: 신규 Program-before-Note, CC0/CC32/Program 순서, imported RPN/NRPN 순서, 같은 tick off/on, release velocity, tempo overflow, time signature 4바이트, SysEx framing.

## 6. W03 트랙과 map을 보존하는 비교

기존 compare_file의 event-only 호출은 호환을 위해 유지하고 verification_scope=channel_events_only를 명시한다. 이 결과를 job의 전체 가져오기 확인에 사용하지 않는다. 새 compare_project_roundtrip은 explicit TrackComparisonBinding과 export receipt가 필수다.

~~~csharp
record TrackComparisonBinding(string SourceTrackId, int ExportedTrackIndex);
record MidiComparisonOptions(
    long ExportTickTolerance,
    bool CompareTempoMap,
    bool CompareMeterMap,
    bool CompareReleaseVelocity);
~~~

반환값은 event_content_equal, track_assignment_equal, tempo_map_equal, meter_map_equal, key_map_equal, message_order_equal, exact_timing_equal, within_declared_timing_tolerance, ignored_fields, differences를 분리한다. 알 수 없는 항목은 false가 아닌 unknown으로 표현한다.

[M2 반영] 비교 입력은 source revision, TrackComparisonBinding, ImportPlacement, ComparisonScope, expected_effective_global_maps를 포함한다. ImportPlacement는 source_origin_tick/source_ppq, host_origin_quarters(정수비), export_origin_quarters(정수비)를 보존한다. Cubase 내부 PPQ를 임의로 480이라고 가정하지 않고, host의 확인된 musical position을 quarter-note 정수비로 변환한다.

기대 export 위치는 hostOriginQuarters + (sourceTick-sourceOriginTick)/sourcePpq - exportOriginQuarters이다. 이를 exportTick/exportPpq와 비교한다. duration에는 origin을 적용하지 않는다. 중간 변환에서 반올림하지 않는다. 단순 sourceTick*exportPpq == exportTick*sourcePpq는 origin이 같은 경우의 특수형이다. RationalMusicalTime helper는 분수 약분과 System.Numerics.BigInteger 중간 연산을 사용하고 외부 tick/PPQ의 기존 상한을 검증한다. 새로운 패키지는 필요 없다. host text/grid로 정확히 표현할 수 없는 origin은 명시된 tolerance가 없으면 POSITION_NOT_REPRESENTABLE이다.

tolerance는 최종 export tick 단위로 고정하며 strict 기본값은 0이다. 허용 오차 통과와 정확한 일치를 구분하고 최대 차이를 반환한다.

tempo 비교는 microseconds_per_quarter 정수, meter는 네 필드로 한다. 동일 tick은 wire order에 따른 유효값을 계산하고 연속 중복 map은 정규화한다. 서로 다른 트랙에 충돌하는 global map은 명시적 해석 없이 성공으로 판정하지 않는다.

트랙별 event multiset 수량을 비교하므로 동일 이벤트 한 개 누락도 differences에 나타난다. event ID와 단순 이름은 음악적 equality에서 제외하되 트랙 바인딩에는 identity evidence를 사용한다. release velocity, MIDI channel, program/CC/pitch/pressure와 raw 음악 상태를 comparison profile에 포함한다. type 0처럼 track assignment를 복원할 수 없는 파일은 event 비교만 가능하다고 반환한다.

파일 비교 결과와 host import 인과성은 분리한다. 올바른 파일을 사용자가 지정했다고 이번 host import가 검증되는 것은 아니다. source revision+hash, export operation receipt, 생성 시점·파일 identity, 트랙 매칭을 W09에서 결합해야 job의 content_verified가 된다.

직접 확인: 같은 channel 트랙 교환, tempo만 변경, 박자만 변경, 480/960 PPQ exact, 960 PPQ 1 tick 차이, release velocity 차이, 중복 누락 수량, source와 같은 옛 파일을 증거로 거부.

## 7. W04 조회 대상과 W05 파라미터·플러그인 탐색

### target read 결함 수정

PluginReadAsync의 list도 ResolveSelectorAsync를 호출하고 TargetArguments를 driver에 전달한다. driver directSnapshot은 resolveTarget 결과의 channel object_id를 BFS 시작점으로 받는다. selected scope는 assertSelected 직후 해당 root를 사용한다. DirectReadAsync의 target snapshot에도 동일 helper를 적용한다.

MixerGetAsync는 parameter_tag와 함께 object_id를 전달한다. write 뒤의 검증과 일반 get이 같은 target/object/tag를 읽게 한다. named pan 경로는 기존 Panner 탐색을 유지한다.

### 페이지 조회

[A1 반영] 객체별 children/parameters를 조회하는 새 동작을 둔다. page_size 상한은 128이다. topology epoch를 Cubase가 제공하는 API로 가정하지 않는다. 최초 조회에서 broker의 EnumerationSnapshot을 만들고 해당 객체의 child ID/unique ID 목록 또는 parameter tag 목록을 실제 enumeration으로 고정한다. 같은 scope의 목록 수집만 수행하고 전체 믹서를 읽지 않는다.

cursor는 snapshot ID, owner/session, broker/driver/project epoch, target identity, object unique ID, plugin instance identity, 조회종류와 다음 index에 묶는다. 클라이언트가 임의 offset을 cursor로 만들 수 없다. 각 페이지는 고정 membership 목록 중 해당 범위의 metadata/value만 새로 읽는다. 값 변경은 무효화 사유가 아니다. 객체 교체나 필요한 child/tag 삭제는 현재 identity/enumeration read로 판별하고 CURSOR_STALE로 반환한다. 새로 추가된 멤버는 새 snapshot에서 반영한다. native topology callback 또는 runtime.revision을 topology 전용 값이라고 가정하지 않는다.

runtime object ID는 영구 문서에 저장하지 않는다. 직접 사례는 129개 parameter의 페이지별 중복·누락 없음, 값만 변경 시 계속 가능, plugin 교체/tag 삭제 시 stale로 구체화한다.

### 플러그인 collection과 교체

collections 조회와 collection_index/collection_scope=active|default|all을 명시한다. default/all은 실제 API의 collection 정보를 사용하고 UID를 임의 구성하지 않는다. all은 UID를 중복 제거하고 슬롯 호환성을 유지한다. 기존 action의 기본 scope=active는 유지한다.

플러그인 할당 plan은 slot unique ID뿐 아니라 loaded class UID, child instance identity, empty 여부를 포함한다. dispatch 직전 같은 슬롯 내용인지 확인한다. 슬롯 identity가 같아도 내용이 달라지면 SLOT_CONTENT_CHANGED로 거부한다. 지원 API가 없는 host는 capability unavailable이며 이름 비교로 우회하지 않는다.

직접 확인: A 선택/B target list, Panner child object_id get, 대상 밖 객체 거부, 두 페이지 연결, 중간 topology 변경, 즐겨찾기 밖 설치 UID, 슬롯 내용 변경 후 no write.

## 8. W06 문서 commit과 W07 영속 workspace

### 문서 변경의 단일 commit

[S5 반영] workspace 문서 변경과 JobRunner 변경은 operation_id+arguments_hash+expected_revision을 필수로 사용한다. 동일 ID/같은 요청은 원래 receipt를 반환하고 다른 요청은 IDEMPOTENCY_CONFLICT다. replay 검사는 revision 비교보다 먼저 한다. 신규 변경의 revision이 맞지 않으면 REVISION_CONFLICT로 무변경 실패한다.

legacy session 문서 호출에서 expected_revision이 생략되면 store lock 안에서 현재 revision을 취해 읽기-수정-검증-commit을 직렬화한다. 명시된 revision은 항상 비교한다. confirmation이 필요한 legacy 변경은 승인 준비 시 내부 source revision을 고정하고 commit 때 다시 비교한다. 대기 중 문서가 바뀌면 새 revision으로 조용히 대체하지 않는다. operation_id는 기존 Server가 최초 전송 전에 발급한 값을 문서 store까지 전달한다.

읽기→사본 변환→검증→문서 revision과 receipt 저장을 하나의 workspace/document lock 안에서 수행한다. lock 안의 변환 함수는 Cubase나 외부 파일을 변경하지 않는다.

~~~csharp
DocumentMutationReceipt Update(
    WorkspaceAttachment attachment,
    string documentId,
    DocumentMutationRequest request,
    Func<MidiCompositionDocument, MidiCompositionDocument> mutate);
~~~

문서 본문, revision, 결과 ID, operation receipts를 같은 envelope에 기록한다. 큰 문서는 immutable content blob+manifest로 나눌 수 있으나 manifest가 유일한 commit 지점이다. 같은 디렉터리 임시 파일을 FileStream.Flush(true)한 후 atomic replacement한다. 저장 실패는 성공으로 반환하지 않는다. 충돌한 사본은 공개하지 않는다.

기존 session 문서도 owner=session인 같은 update primitive를 사용하여 중복 add_notes/부분 batch 문서 변경을 방지한다. 공개적으로 workspace를 선택하지 않은 호출의 session 격리와 입력 모양은 유지한다. 기존 API는 operation_id를 이미 받으므로 broker 내부 전달 누락을 해결한다.

### 식별자와 접근

영속: WorkspaceId, DocumentId, DocumentRevision, JobId, StepId, OperationId, ArtifactId.
일시: ClientSessionId, AttachmentId, target_handle, UI token, runtime object ID, 각 epoch.

새 workspace 생성 때 broker는 고엔트로피 resume capability를 만들고 hash만 workspace 접근 manifest에 둔다. 원문은 현재 Server/BrokerClient 사이의 비공개 연결 credential 저장소에 보관하며 일반 MCP 결과·LLM prompt·journal에는 출력하지 않는다. 공개 도구는 workspace ID와 session-bound attachment handle만 받는다.

서버 프로세스 재시작 뒤 같은 credential을 로드할 수 있도록 전용 로컬 credential 파일을 사용한다. 파일은 해당 Windows 사용자만 접근하도록 기존 per-user state root의 ACL 경계를 사용한다. 새 credential 저장소 파일은 공개 문서/아티팩트와 분리한다. 다른 MCP 등록은 같은 credential 파일을 자동 공유하지 않는다.

[S1 반영] BrokerClient.CreateWorkspaceAsync와 AttachWorkspaceAsync는 전용 내부 응답 타입 PrivateWorkspaceHandshake를 사용한다. raw capability는 이 메서드 안에서만 소비하고 PrivateWorkspaceCredentialStore에 기록한다. 공개 CubaseTools에는 sanitized WorkspaceAttachment만 반환한다. generic SendAsync의 JSON 직렬화 경로에 secret를 넘기지 않는다. workspace 생성 성공은 private credential의 영속 저장 성공 이후에만 공개한다. 저장 실패면 공개 성공을 반환하지 않고 생성 identity와 복구 가능한 내부 receipt를 보존한다.

credential namespace는 MCP 등록 설정의 client_profile_id에 묶는다. 일반 도구 인자로 namespace를 바꿀 수 없다. profile ID는 인증 수단이 아니고 attach 때 capability hash 검증은 항상 필요하다. 같은 등록의 서버 재시작만 같은 namespace를 로드한다. create_workspace는 persistent client_profile_id가 없으면 CLIENT_PROFILE_REQUIRED로 무변경 실패하며 기존 legacy session 문서 호출은 계속 가능하다. profile ID 없는 memory attachment는 이미 존재하는 workspace의 명시적 grant/attach에만 허용하며 같은 server process의 reconnect만 지원한다. 프로세스 재시작 복구는 지원하지 않고 다른 profile 디렉터리를 검색하지 않는다. 등록용 CLI가 설정한 profile ID를 사용하며 이번 명세에서 기존 사용자 설정을 자동 수정하지 않는다.

journal의 내부 durable owner scope는 인증된 attachment에서 broker가 생성한다. 요청자가 OwnerHash/이전 ClientSessionId/다른 workspace의 job scope를 선택할 수 없다. 기존 ExecutionJournal.Get(session, operationId)는 유지한다.

다른 클라이언트에 workspace를 붙일 필요가 있으면 기존 confirmation을 이용한 명시적 grant/attach를 수행하고 새 credential을 발급한다. WorkspaceId 또는 Windows SID 일치만으로 전 세션 문서를 노출하지 않는다. 임의 clientSessionId 주입은 허용하지 않는다.

attach는 데이터 소유권을 복원할 뿐 예전 target handle이나 confirmation을 되살리지 않는다. 공개 입력에 capability 원문이 불가피한 구현을 택할 경우에는 이 명세를 바꾸어 비밀 전달/보관 방법을 먼저 구체화해야 하며 현재 안에서는 선택하지 않는다.

### schema와 migration

legacy MidiCompositionDocument schema 1은 그대로 읽고 기존 session 경로에 둔다. workspace 문서 schema 2로 copy migration할 때 원본을 보존하고 새 revision, globally unique event ID, wire order provenance, defaulted metadata를 기록한다. 미래 schema는 UNSUPPORTED_DOCUMENT_SCHEMA로 저장을 거부한다.

workspace manifest schema, job schema, document schema는 서로 별도 버전이다. 호스트 wire 변경과 자동으로 함께 올리지 않는다. 알려지지 않은 필드를 조용히 버린 뒤 새 버전 파일로 저장하지 않는다.

직접 확인: 동시에 같은 revision 수정 중 한 건만 commit, 응답 유실 후 같은 ID 중복 추가 없음, crash 시 문서/receipt 한 쌍, 다른 client attach 거부, 정상 재연결 attach, v1 copy migration, 미래 schema 거부.

## 9. W08 곡 구조와 연주 표현

파트를 phrase의 실체로 사용하고 중복 시간 모델을 만들지 않는다.

- Document: Sections, PerformanceProfiles, revision.
- Track: Role, InstrumentProfileId, optional pitch range.
- Part: SectionId, MotifId, VariationOfPartId.
- Event: PerformanceGroupId, ArticulationId.
- Section: Id, Name, StartTick, LengthTicks.

MusicalTimeMap은 tick↔bar/beat와 tick↔seconds를 담당한다. bar length=PPQ*4*numerator/denominator를 정수비로 표현한다. step tempo의 구간 시간은 deltaTick*microsecondsPerQuarter/(PPQ*1000000). 템포 변화 지점마다 합산한다. SMF step tempo와 Cubase ramp tempo를 혼동하지 않는다. ramp를 쓰려면 ramp를 읽고 정의된 샘플링 오차로 컴파일하는 별도 host capability가 필요하다.

시간 오프셋은 compose document origin과 Cubase import origin을 분리해 저장한다. 오디오 예상 길이는 range_end_seconds-range_start_seconds+explicit_tail_seconds다.

PerformanceProfile은 chord timing group, accent, velocity/gate 범위, instrument range, articulation→keyswitch/CC 규칙을 담는다. keyswitch는 일반 선율 음역 검사에서 구분하고, pre-roll이 필요한 경우 score origin 이전에 음을 잘라 넣지 말고 프로젝트 pre-roll/origin을 명시한다. 같은 표현을 CC와 native lane 양쪽에서 중복으로 소유하지 않는다.

음악적 제약은 명백한 오류와 스타일 판단을 분리한다. 중복/음역/불가능한 길이·매핑은 구체 오류로 반환한다. 도약·불협화음·당김음·왜곡은 곡의 의도가 될 수 있으므로 보편적인 금지 규칙으로 만들지 않는다.

외부 LLM 또는 다른 작곡 모델이 의도를 결정하며 서버는 그 의도와 수정 범위를 보존한다. 내부 생성 모델과 신규 모델 의존성은 필수가 아니다.

## 10. W09 MIDI 가져오기와 결과 확인

### 입력 고정과 origin

plan에 document revision, source digest, rendered hash, import options, import origin, project identity/epoch, 기존 channel identities를 고정한다. 재계획 중 문서가 바뀌면 새 revision을 몰래 사용하지 않는다.

트랙 태그는 원래 이름+operation tag만으로 만들지 않는다. 이름이 같은 원본 트랙도 구분하도록 operation 식별자와 source track ID/ordinal을 포함한 unique tag v2를 사용한다. hash collision과 길이 제한을 생성 단계에서 검사한다. 매핑은 반드시 1:1이며 missing/duplicate/ambiguous는 성공이 아니다.

[M2 반영] tempo_policy는 preserve_project 또는 apply_document로 고정한다.

preserve_project는 source tempo/meter를 적용하지 않는다. expected maps는 import 직전 관측한 프로젝트의 유효 global maps다. raw import 사본의 conductor 처리와 host 옵션이 이 정책을 충족하도록 설정한다. 관리 트랙 generation 교체의 기본값이다. 프로젝트 map이 90 BPM이고 source가 120 BPM이어도 유지된 90 BPM이 정답이다.

apply_document는 관리 프로젝트의 전역 map을 문서 map에 맞추는 명시적 작업이다. source 변화 위치에 ImportPlacement를 적용해 expected maps를 만든다. 기존 외부 프로젝트에서 map 변경은 영향 범위를 별도로 구체화한다. 실제 적용/관측 adapter가 없으면 MAP_APPLICATION_UNSUPPORTED 또는 MAP_APPLICATION_UNVERIFIED로 남긴다.

ComparisonScope는 프로젝트 구간 [start,end)와 비교 차원을 고정한다. 부분 비교는 시작점의 유효 tempo/meter와 내부 변화 지점을 비교하고 범위 밖 보존까지 주장하지 않는다. content_verified는 이 정책·scope의 expected maps와 트랙 이벤트가 모두 일치할 때만 반환한다. 비영점 예시(문서 tick0→프로젝트9마디), preserve_project 90/120BPM, apply_document, 서로 다른 PPQ에서 origin 무반올림을 직접 확인에 포함한다.

transport를 멈추고 시작 위치/tempo import 정책을 설정한다. import options adapter는 신규 MIDI track 여부, tempo/map 처리, source origin에 영향을 주는 값을 읽고 지정한다. 현재처럼 OK 버튼만 누르는 것은 controlled import로 인정하지 않는다. 읽을 수 없으면 IMPORT_OPTIONS_UNVERIFIED로 결과를 남기고 content verification 외 종속 변경은 진행하지 않는다.

### 증거 export 경로

일반 경로는 File > Export > MIDI File, unique path, export options 설정이다. export profile은 raw_events와 rendered_midi를 구분한다. raw_events에서는 Inspector 변환/transpose/velocity/delay/MIDI insert·send/automation의 bake 여부를 명시하여 원본 노트가 임의 변형되지 않도록 한다. 읽지 못하는 옵션은 unknown이다.

기존 File / Write MIDI File to Project Folder 경로는 알려진 source project 경로와 옵션이 고정된 지원 프로필에서만 fast path로 사용한다. 같은 project-name.mid가 이미 있으면 자동 덮어쓰지 않는다. 일반 export를 unique staging path로 수행하는 것이 반복 가능한 기본 경로다.

전체 SMF에서 tagged track들을 추출한다. selected-track-only export API를 가정하지 않는다. current project revision/epoch, export request, 파일 hash·생성 관측, 옵션 evidence와 source mapping을 합쳐 ImportEvidenceReceipt를 만든다. tempo track 활성 여부도 확인한다. 공식 export는 비활성 시 현재 tempo/meter만 내보낼 수 있기 때문이다.

### 관리 MIDI 수정 경로

새 import는 기존 template MIDI part에 직접 삽입하는 기능이 아니다. 기본 구현은 새 MIDI track 생성 후 instrument route를 명시적으로 연결한다.

기존 관리 트랙 수정은 transport stopped 상태에서 새 generation의 변경 트랙을 import→content verify→route verify한 뒤 old generation mute/new generation unmute를 순차 확인한다. 모든 입력을 동시에 재생하는 상태에서 교체하지 않는다. active generation metadata commit은 두 상태가 확인된 뒤 한다. 중간 실패는 실제 mute 상태와 두 트랙의 receipt를 남기며 자동 삭제/Undo하지 않는다. 같은 악기 트랙은 재사용할 수 있어 preset state를 보존한다.

기존 프로젝트 adoption은 MIDI export와 현재 악기/route를 읽어 source snapshot을 만든 뒤 명시적으로 관리 대상으로 편입한다. 읽지 못한 기존 plugin state와 native automation은 추측해서 대체하지 않는다. native in-place edit adapter는 별도로 capability를 선언하며 위 관리 경로가 그 기능의 구현 완료를 의미하지 않는다.

직접 확인: 동명 원본 두 트랙, import origin offset, 일부만 생성, 현재 프로젝트 전체 SMF에서 대상 추출, stale export 거부, options 미확인, tempo 활성/비활성, generation 교체 중단 상태.

## 11. W10 악기와 라우팅 및 native 표현 어댑터

InstrumentProfile: profile ID/revision, plugin UID, preset/state reference와 hash, library requirements, MIDI channel/group, output bus, articulation mapping, 주요 parameter selectors, load timeout, verification method.

preset reference는 설치환경에서 실제로 찾은 파일/MediaBay 항목을 사용한다. 이름만 같거나 UID만 같은 상태로 음색 일치 판정을 하지 않는다. 악기 로딩 완료와 samples-ready는 별도 상태다.

### 실제 실행 경로

| 기능 | 기본 경로 | 확인 결과 |
| --- | --- | --- |
| 플러그인 class 할당 | API 1.3 catalog + trySetSlotPlugin | loaded UID·slot instance |
| preset 재현 | 템플릿의 preset 상태 또는 MediaBay instrument preset 로딩 | preset identity/hash, 주요 값, 필요한 samples-ready evidence |
| MIDI→악기 | MIDI track Inspector Output Routing과 Output Group and Channel | 유일한 instance 경로·channel 읽기 |
| volume/pan/EQ/send 값 | 실제 발견한 DirectAccess object/tag | 동일 target/object/tag 재읽기 |
| group/FX/sidechain | 지원 template route 또는 확인 가능한 routing UI adapter | source→destination 연결 확인 |
| MIDI expression | SMF CC/pitch/keyswitch compiler | 문서/roundtrip 비교 |
| native automation lane | automation track→parameter menu→Draw/Line의 GUI adapter | 가능한 지점/재생 parameter 관측과 한계 |
| Note Expression/Expression Maps | 호스트 UI·프리셋 지원 adapter | 실제 읽기 가능한 데이터만 검증 |

[A2 반영] 공통 helper EnsureSelectedTrackAsync(TargetIdentity expected, SelectionProfile profile, CancellationToken)로 실제 선택을 먼저 만든다. 현재 driver selected identity가 expected이면 입력을 보내지 않는다. 아니면 fresh UI snapshot의 유일한 tagged track label을 선택한 뒤 driver identity를 읽는다. 지원 UI 경로가 없으면 기존 next/previous 명령을 명시적 step limit와 방문 identity 집합으로 제한 탐색한다. 반복·경계·숨김·동명·관찰 불가는 TRACK_SELECTION_UNRESOLVED다. bank index를 Project 트랙 순서로 가정하지 않는다. SelectionReceipt는 expected/observed identity, 사용 경로, epoch, mutation_sent를 담는다. Output Routing 메뉴를 열기 직전에도 identity를 다시 확인한다. 이 helper는 routing, 기존 악기의 preset, native automation 대상 선택에 공유한다. 선택 실패 뒤 routing mutation은 시작하지 않는다.

UI adapter는 fresh owned window, exact selected target, semantic labels/enum choices, 지원 언어·DPI 프로필을 사용한다. 고정 화면 좌표를 환경 전체에 공통으로 하드코딩하지 않는다. controls가 없으면 OCR/좌표 해석을 사용하되 읽기 가능한 결과를 반환한다. 라우팅 대상이 동명 instance 여러 개이면 자동으로 첫 항목을 고르지 않는다.

공식 UI 경로는 확인되었지만 이 환경에서 실제 control binding과 native automation point read-back을 검증한 것은 아니다.

[A3 반영] capability와 실행 상태를 분리한다. capability는 available/requires_setup/unsupported이고, execution state는 기존 not_started/applied/unknown 등의 의미에 맞춰 stage state로 applied_unverified/verified를 구분한다. 별도 pause_reason은 PLUGIN_LOAD_PENDING, MISSING_SAMPLES, LICENSE_DIALOG, OPTIONS_UNOBSERVABLE, WAITING_ENVIRONMENT다. adapter 결과는 operation_id, observed_dialog(kind/owner/evidence artifact), next_allowed_action을 포함한다.

plugin load_timeout 내에는 상태 관찰만 한다. timeout·미지원 modal·missing asset/license·읽지 못한 옵션은 checkpoint에서 pause한다. 모호한 dialog에 Enter/Escape를 보내지 않는다. 재개는 원 operation ID를 유지하고 fresh observation부터 시작하며 옛 UI token/좌표는 재사용하지 않는다. 이전 적용 여부가 불명확하면 preset/import/export를 재호출하지 않는다. 완료 증거가 생기면 receipt를 갱신하고 다음 단계로 간다. 미전송이 확인된 작업 또는 별도로 계획·승인된 다음 조작만 새로 dispatch한다.

PlanRun은 required capability가 requires_setup/unsupported이면 executable=false와 정확한 사유를 반환한다. optional capability 생략은 사용자가 선택한 plan에만 허용한다. 단순 인터페이스 정의나 GUI click만으로 지원 완료를 선언하지 않는다.

Preset 적용은 삽입/EQ 같은 기존 상태를 바꿀 수 있으므로 처음에는 새 instrument 또는 작업 사본에서 적용한다. 기존 slot 교체는 예상 loaded state와 승인 범위를 고정한다. 지원되지 않는 플러그인에서 임의 대체 음색을 자동 선택하지 않는다.

## 12. W11 단계 실행과 재개

기존 Batch의 최대 32 작업/180초 및 성공 의존 규칙은 유지한다. 장기 작곡은 CompositionJobRunner가 기존 controller primitive를 순차 호출한다.

### 출력 바인딩

각 단계 입력은 literal 또는 typed OutputReference다. 임의 JSONPath/코드 실행/문자열 치환을 허용하지 않는다. output kind는 DocumentVersion, ImportedTrackSet, InstrumentInstance, RoutingReceipt, MidiEvidence, RenderArtifact 등 정해진 타입이다.

참조는 앞 단계만 가리키고 그래프 cycle을 거부한다. 참조가 필요한 evidence, source revision/hash, producer operation ID, current project identity와 호환되는지 확인한다. 이름이 같은 기존 트랙으로 바꿔 연결하지 않는다.

### 의존 조건

- verified: 필요한 postcondition이 검증된 출력만 다음 musical mutation에 사용.
- identity_observed: 이번 import의 새 트랙 identity가 관찰됐으나 content 미검증. 지정된 evidence 단계에만 전달.
- outcome_unknown: 일반 종속 단계 금지. read-only reconciliation만 허용.

evidence 단계도 host에 영향을 줄 수 있다. 이를 read-only로 위장하지 않는다. permit 목록은 owned MIDI evidence export, 동일 target state read, 파일 분석으로 제한하며 동일 job 승인 envelope와 mutation lease를 적용한다. 임의 command/plugin/mixer write를 evidence로 등록할 수 없다.

[S4 반영] OutcomeUnknown에서는 host export를 실행하지 않는다. read-only reconciliation이 해당 producer operation의 source/provenance와 새 owned target identity를 입증한 경우에만 근거와 함께 AppliedUnverified(identity_observed)로 durable 전이한다. 그 commit 뒤에 기존 승인 범위 안의 지정 evidence export가 가능하다.

import identity 재관측의 최소 조건은 저장된 operation/source revision/hash·고유 tag·사전 channel baseline, 같은 관측 가능한 project identity/epoch, 각 source tag당 유일하며 baseline에 없던 target, source submission에 연결된 stage receipt다. project/driver 재시작으로 이 근거가 끊기거나 tag가 모호하면 REBIND_REQUIRED에 머무른다. 이름 일치·transport stopped·dialog 닫힘만으로 전이하지 않는다. 충분한 근거가 없으면 Unknown을 유지하고 새 ID 재import도 하지 않는다.

### 실행 상태와 crash 복구

Planned → PreparedNotSent → Dispatching → AppliedUnverified 또는 Verified.
오류/부분 적용/취소는 FailedNotApplied, PartiallyApplied, OutcomeUnknown, CancelRequestedAfterDispatch로 구분한다.

- operation ID는 job+step+generation에 대해 고정한다. 같은 논리 시도에 새 ID를 만들어 unknown을 우회하지 않는다.
- dispatch 전에 StepRecord를 durable 저장한다. runtime의 authoritative step 상태는 JobStore 한 곳이다.
- document effect는 W06의 원자적 mutation receipt가 권위있는 commit 증거다.
- host effect는 기존 ExecutionJournal의 flush-before-dispatch를 호출한다. journal과 JobStore 업데이트 사이 crash면 성공 추정 대신 unknown으로 복구한다.
- 결과 출력은 JobStore의 typed receipt와 ArtifactStore에 원문 저장. 진단 journal Redact 결과를 역변환하지 않는다.
- restart에서 이전 target_handle/runtime ID/UI token/selection을 재사용하지 않는다. provenance+현재 관측으로 같은 대상임을 확인한 뒤 새 handle을 발급한다.
- 대상 이름만 같거나 증거가 모호하면 REBIND_REQUIRED이다.
- request_cancel은 취소 요청이다. 이미 시작된 Cubase 렌더의 종료나 rollback을 의미하지 않는다.
- 연결 해제 기본 정책은 현재 dispatch의 관측을 마친 뒤 checkpoint에서 pause. 명시적인 continue_on_disconnect가 승인된 job만 계속 진행한다.
- broker idle 종료는 clients==0 외에 active jobs==0, in-flight effects==0을 요구한다.
- host mutation은 한 lease에서 순차 실행한다. AsyncLocal reentrant lease 안에서 Task.WhenAll로 host 변경을 병렬화하지 않는다. 독립적인 파일·score 분석만 병렬 가능하다.

### 승인 범위 연결

기존 confirmation을 유지한다. job plan에는 source revision/hash, template identity, 목적지, 생성할 역할, 허용 plugin/preset, output profile, 단계 종류, typed result reference를 구체적으로 담는다.

[S2 반영] 최초 start_run commit에서 유효한 기존 confirmation이 필요한 경우 이를 한 번 소비하고 첫 effect 전에 RunAuthorizationReceipt를 JobStore에 durable하게 기록한다. 이 receipt는 JobId, PlanHash, source revision/hash, 등록 owner, 허용 typed reference·target 범위, output naming/overwrite 범위, continue_on_disconnect 값에 묶는다. confirmation이 필요 없는 명시적 요청도 원래 risk classification과 요청의 실행 범위를 같은 receipt에 기록한다.

이 receipt는 지정된 유한 job에 대한 기존 승인 기록이며 범용 실행권한이 아니다. terminal/cancel/revocation 후 다른 job에 재사용하지 않는다. 같은 owner가 재접속하여 같은 plan 범위로 재개할 때 receipt를 검사하고 old confirmation_id는 복원하지 않는다. workspace 접근권한 grant와 job 실행권한은 별개이며 다른 등록이 데이터를 붙였다는 사실만으로 미완 job을 실행할 수 없다.

새로 생성되는 target의 ID를 미리 알 수 없으므로 '이 job의 특정 producer step이 만들고 관측한 target만'이라는 제약을 승인 범위에 포함한다. 실제 target은 실행 직전 해당 provenance로 바인딩한다. 기존 target 변경은 기존 identity/hash 조건을 유지한다. 찾지 못했다고 같은 이름의 기존 트랙, 다른 UID, 다른 파일에 대체 적용하지 않는다. 계획 범위가 바뀔 때만 기존 승인 절차로 새 구체 계획을 받는다.

## 13. W12 프로젝트와 오디오 출력

### 프로젝트 준비

자동화 기본은 승인된 템플릿 open→소유한 새 작업 경로 save_as→현재 프로젝트/파일 관측이다. File New 명령을 호출한 것만으로 준비 완료라고 하지 않는다.

템플릿 hash와 source file identity를 plan에 묶고, 원본 media 참조 및 필요한 library 목록을 확인한다. Save As는 외부 audio를 복사하는 프로젝트 archive와 같지 않다. portable 결과물이 필요하면 Cubase Back up Project 등 실제 media 수집 경로가 별도 필요하고 이 능력도 명시한다.

open 후 unsaved/activation/missing-plugin dialog는 종류별 adapter로 처리한다. 작업계획에 포함된 activation만 자동 수락한다. 기존 작업의 save/discard는 사용자 의도에 포함된 정책에 따라 명시한다. UI에서 보이지 않는 저장 경로를 제목만으로 확정하지 않는다. broker가 소유한 open/save_as 동작+file identity+project epoch를 함께 사용한다.

### ExportPlan

output bus/channel identity, document revision, start/end tick와 host locator text/time_format, tempo-map digest, sample rate/bit depth/channels/format, tail_seconds, staging path, 최종 path, overwrite 정책을 포함한다.

지원 프로필별 ConfigureExportAsync/ReadExportSettingsAsync를 구현하여 설정과 read-back을 수행한다. 기존 48k/24bit 경로는 하나의 profile이다. 사용자 사전 설정이 계속 필요한 경로는 setup_required로 표기하고 완전 무인 프로필로 광고하지 않는다.

OCR의 i/1/0/o 치환이나 경로 prefix 일치만으로 exact path/filename identity를 증명하지 않는다. UI read-back은 중간 증거이며 최종 실제 파일 경로·hash·형식을 확인한다. 끝에 생략표가 있는 경로는 exact_path_unknown으로 남긴다.

출력 직전 동일 프로젝트, range, bus, mute/solo/automation read 상태를 다시 읽는다. API/UI에서 읽을 수 없는 상태는 known template profile 또는 unverified 결과로 구분한다. 같은 길이의 다른 구간을 출력해도 길이만 맞으면 성공하는 판단을 방지한다.

### staging과 publish

Cubase는 attempt별 unique staging 파일에 출력한다. format/header와 실제 PCM을 관측하고 exporter 완료/잠금 해제, data chunk 전체, 예상 길이, 안정된 완료 상태를 결합한다. 일시적으로 크기가 멈췄다는 이유만으로 완료로 판단하지 않는다.

[S3 반영] 최종 경로 publish는 같은 volume의 stage로 준비한다. overwrite=false는 마지막 File.Move에서도 false다. managed job의 기본은 계획에 미리 포함된 generation별 새 경로에 no-overwrite publish다.

현재 확정한 구현 범위에서 arbitrary existing file에 대한 atomic conditional overwrite backend는 미지원이다. 명시적인 덮어쓰기 요청은 ATOMIC_OVERWRITE_UNSUPPORTED 또는 FILE_CONFLICT로 종료하고 검증된 staging을 보존한다. 새 경로가 원래 승인된 naming policy 안에 있을 때만 자동 사용하며 요청 목적지를 조용히 바꾸지 않는다. 파일 identity 읽기 후 pathname replace를 atomic CAS라고 부르지 않는다.

기존 legacy 도구의 overwrite 입력은 호환 대상으로 남지만 새 strict job의 atomic publish 성공 근거로 사용하지 않는다. legacy 경로의 충돌 검사 한계는 명시하고, no-overwrite의 최종 move 결함은 공통 수정한다. 엄격한 overwrite가 필수인 plan은 이 능력이 추가 구현되기 전 executable=false다.

partial/unknown output을 자동 삭제하지 않는다. 완료 파일이 있어도 job receipt commit 전 crash면 파일 hash/plan으로 reconciliation할 수 있으나 렌더를 다시 시작하지 않는다.

master와 stems는 같은 range와 profile revision을 공유한다. stem 선택은 실제 bus/track selection backend가 있는 경우만 지원한다. 실제 전체 mix를 여러 번 저장해 stem이라고 부르지 않는다.

## 14. W13 오디오 관측과 제한된 수정

AudioSignalAnalyzer는 WAV를 스트리밍 decode한다. 현재 기본 PCM 24-bit뿐 아니라 명시 지원한 PCM16/24/32, float32와 extensible subformat을 정확히 식별한다. blockAlign, data size, finite sample을 확인하고 전체 파일을 반복 ReadAllBytes하지 않는다.

기본 반환: frame count, duration, channel별 sample peak, RMS, DC offset, nonfinite count, full-scale sample run, threshold 기반 무음 구간, 시작/끝 신호 위치, 채널 상관/에너지 차이. sample peak는 true peak가 아니다. RMS는 LUFS가 아니다. 계산하지 않은 metric은 null+unsupported이지 0이나 pass가 아니다.

threshold는 delivery/performance profile에 명시한다. 곡 전체 또는 특정 휴지부의 무음을 오류로 고정하지 않는다. 악기 발음 확인은 source role의 예상 발음 구간과 제한된 audition/stem evidence를 결합한다. 전체 mix가 비무음이라는 사실만으로 모든 악기가 발음했다고 판단하지 않는다.

loudness/true-peak가 요구되면 기준 알고리즘을 구현·확인한 analyzer backend를 연결하고 algorithm/version을 반환한다. 아직 구현되지 않은 값이 필요한 delivery profile은 metered_delivery_unavailable이다. 새로운 외부 analyzer 설치를 이번 명세의 숨은 의존성으로 넣지 않는다.

오디오 파일은 workspace/job artifact ID+hash+MIME+sample range로 공개한다. cubase_composition get_artifact는 접근권한 있는 local artifact reference/URI를 반환한다. 클라이언트가 audio modality를 지원하지 않으면 외부 청음 평가 상태를 unavailable로 유지한다.

품질 피드백은 source revision, 구간, 문제, 근거 artifact, 제안 편집, confidence를 담는다. 변경은 새 revision의 명시적 score/parameter patch다. 수정할 구체 문제가 있을 때만 해당 구간을 다시 렌더한다. 기술 수치 통과를 음악적 완벽성으로 표시하지 않는다. retry/repair 횟수는 job 계획에 명시된 범위 안에서만 쓰며 상시 무한 평가 루프·별도 CI gate를 만들지 않는다.

## 15. W14 호환·문서·최소 검증

기존 도구 입력과 protocol 2 envelope는 유지한다. capability negotiation에 workspace_v1, composition_run_v1, midi_compare_v2, direct_object_pages_v1, plugin_collections_v1, export_profiles_v1을 명시한다. 서로 다른 서버/broker/driver 조합에서 새 동작을 모르면 명확히 unsupported를 반환한다.

새 driver 동작이 필요한 조회 기능은 driver feature flag/build identity로 구분한다. 기존 driver contract 2에서 additive operation을 feature-detect할 수 있는지 먼저 확인하고, 의미가 바뀌는 wire 변경이 있을 때만 contract를 올린다. 단순 broker workspace 추가 때문에 wire를 바꾸지 않는다.

CapabilityRegistry와 MCP Description은 실제 지원 수준을 일치시킨다. 예: track list가 64-bank 설명인지 실제 DirectAccess 256-channel 범위인지 정리하고 truncation을 숨기지 않는다. README의 현재 live 기록은 해당 base/fixture 범위를 유지하며 새 기능을 live validated로 승격하지 않는다.

### 검증 적용 원칙

이 준비 작업에서는 빌드/테스트/실기기를 실행하지 않았다. 구현 시 변경 지점에 필요한 가장 낮은 단계만 수행한다.

- L1: 변경된 프로젝트의 컴파일·generated JS syntax/type 계약 확인.
- L2: 버그 재현/수정 확인이 가장 싼 아래 직접 사례.
- L3: 공개 인터페이스/공유 소유권/저장 로직 변경에 대응하는 해당 모듈 검사만.
- L4 전체 solution test/E2E/benchmark/coverage/CI는 이번 계획의 자동 실행 항목이 아니다. 별도 명시 요청 없이는 실행하지 않는다.
- 새 테스트 프레임워크·CI·fixture 시스템을 만들지 않는다. 기존 xUnit/driver vm/FakeHost/FakeUi에 필요한 사례만 추가한다.
- 같은 실패 3회 수정·재실행 후에도 해결되지 않으면 그 실패만 중단해 원인과 선택지를 알린다.
- mock은 오케스트레이션 분기 검증에만 사용하고 실제 Cubase API/GUI 동작 검증을 대체하지 않는다.

관련 기존 파일:

- tests/CubaseCompleteMcp.Tests/MidiCompositionTests.cs
- tests/CubaseCompleteMcp.Tests/G02TargetSafetyTests.cs
- tests/CubaseCompleteMcp.Tests/G03VerificationBatchTests.cs
- tests/CubaseCompleteMcp.Tests/G04WorkflowTests.cs
- tests/CubaseCompleteMcp.Tests/DriverContractTests.cs 및 DriverContract/driver-contract.mjs
- tests/CubaseCompleteMcp.Server.Tests/McpContractTests.cs

구현 후 명령 형태의 예시는 dotnet test <관련 csproj> --filter "FullyQualifiedName~<추가한 직접 case>" --verbosity quiet 이다. 새 case 이름이 존재하기 전 이 명령을 실행하거나 실행했다고 기록하지 않는다. 실행 환경은 기존 프로젝트의 Windows/.NET 요구조건을 따른다.

### 실기기에서만 확인할 항목

host profile별 실제 preset/library ready, UI routing, MIDI export/import options, native automation/Expression Maps/Note Expression, output bus/range/settings, 실제 발음/믹스, 재연결 target rebind. 현재는 pending_live이며 설계 결함의 합격과 구분한다.

## 16. 구현 순서와 병렬 작업 경계

1. 공유 MIDI 모델 변경을 연결 담당자가 먼저 고정한 뒤 W01/W02/W04의 helper·broker/driver 작업을 분리한다. MidiComposition.cs 공통 모델은 동시 편집하지 않는다. W03은 W02의 모델, W05는 W04의 scoped traversal을 사용한다.
2. W06 문서 commit 후 W07 workspace를 붙인다. W08 음악 구조는 W01/W02/W06을 사용한다.
3. W09 evidence와 W12 project/export는 W03/W04/W06 기반으로 구현한다.
4. W10 instrument/routing adapter는 scoped target과 host profile을 사용한다.
5. W11 runner는 typed primitive와 receipt가 실제 구현된 뒤 연결한다. 동작하지 않는 adapter를 success stub으로 채우지 않는다.
6. W13 audio와 feedback을 실제 render artifact에 연결한다.
7. W14는 각 변경의 public contract/docs와 함께 갱신하며 마지막에 전체 검증을 새로 붙이지 않는다.

한 파일을 여러 구현자가 동시에 편집하지 않는다. 특히 MidiComposition.cs 모델, StandardMidiFile.cs의 metadata, CubaseTools/OperationPlanner/Contracts는 연결 담당자가 합친다. host 조작의 병렬화는 하지 않는다.

## 17. 근거

- 저장소 기준: https://github.com/muhwagwa0112/cubase-complete-mcp/tree/f3f88b003767df6eb056221d9731ff4870a0db22
- 현재 지원 범위: https://github.com/muhwagwa0112/cubase-complete-mcp/blob/f3f88b003767df6eb056221d9731ff4870a0db22/docs/capability-matrix.md
- MIDI 문서 계약: https://github.com/muhwagwa0112/cubase-complete-mcp/blob/f3f88b003767df6eb056221d9731ff4870a0db22/docs/midi-composition.md
- API 1.3: https://steinbergmedia.github.io/midiremote_api_doc/new_in_v1.3/
- API 버전: https://steinbergmedia.github.io/midiremote_api_doc/versions/
- MIDI output routing: https://www.steinberg.help/r/cubase-pro/15.0/en/cubase_nuendo/topics/recording/recording_setting_the_midi_channel_and_output_t.html
- instrument preset: https://www.steinberg.help/r/cubase-pro/15.0/en/cubase_nuendo/topics/mediabay/mediabay_loading_instrument_presets_t.html
- MIDI export와 tempo 활성 상태: https://www.steinberg.help/r/cubase-pro/15.0/en/cubase_nuendo/topics/track_handling/track_handling_exporting_midi_tracks_as_standard_midi_file_t.html
- native automation GUI: https://www.steinberg.help/r/cubase-pro/15.0/en/cubase_nuendo/topics/automation/automation_manual_writing_of_automation_data_t.html

공식 문서는 실행 경로의 존재를 뒷받침하며, 이 환경의 UI binding 또는 새 구현의 성공을 증명하지 않는다. 코드의 직접 확인 사항과 신규 제안은 각 절에서 구분했다.
