# Cubase MCP 구현 준비 패키지

기준일: 2026-11-15. 저장소: `muhwagwa0112/cubase-complete-mcp`.

기준 커밋: `f3f88b003767df6eb056221d9731ff4870a0db22`.

이 패키지는 기존 Cubase MCP를 지속적인 작곡 작업에 연결하기 위한 **구현 전 수정 명세**다. 실제 제품 소스의 패치나 실행 파일이 아니며, 코드 구현·빌드·테스트·Cubase 실행은 수행하지 않았다. 이번 게시 범위는 구현 준비 자료다.

## 포함 파일

| 파일 | 목적 |
| --- | --- |
| `docs/CUBASE_AUTOMATION_IMPLEMENTATION_SPEC.md` | 변경할 실제 파일·심볼, 알고리즘, 공개 계약, 실패·재개 규칙, 지원 한계 |
| `plans/implementation-work-items.json` | W01–W14의 의존 관계, 변경 위치, 결정 사항과 필요한 직접 확인 사례 |
| `contracts/proposed-contracts.cs.txt` | 입력·출력·receipt·상태 계약의 C# 표기. 컴파일 또는 제품 적용하지 않은 설계 참고 자료 |
| `examples/composition-run.json` | typed output reference로 다음 단계 입력을 연결하는 계획 예시. 현재 서버에 바로 실행할 수 있는 요청이 아님 |
| `plans/design-review.json` | 음악 품질·자동화·안정성 검수의 범위, 해결 항목, 실제 판정과 미검증 항목 |

## 구현 착수 순서

1. 공유 MIDI 모델의 담당자를 정한 뒤 W01/W02/W04를 파일 충돌 없이 나눈다. 네 가지 직접 결함은 파트 누락, 동시 tick 순서, plugin 조회 대상, mixer child object 전달이다.
2. W03의 엄격 비교, W06의 문서 commit, W07의 workspace 소유권·재접속, W08의 곡 구조를 연결한다.
3. W09의 MIDI 인과 증거, W10의 악기·라우팅, W12의 프로젝트·출력을 실제 가능한 adapter로 구현한다.
4. 이 primitive들이 동작할 때 W11 runner와 W13 오디오 피드백을 연결한다. 인터페이스만 있는 adapter를 성공 처리하지 않는다.
5. W14의 API·capability·문서는 각 변경과 함께 갱신한다. 명세에 새 의존성·새 CI·전체 테스트 자동 실행은 포함하지 않았다.

호스트 변경은 순차 실행한다. 파일/score 분석만 독립성이 확인된 경우 병렬 처리한다.

## 합격의 의미

검수의 통과 대상은 **현재 식별된 문제를 코드로 수정할 수 있을 정도로 정해진 구현 명세**다. 최종 판정은 `plans/design-review.json`에 기록한다. 실제 무인 완주, 샘플 로딩, UI binding, 음악적 완성도, 장애 후 호스트 상태 복구는 `pending_live`다.

지원되지 않는 기능은 계획 단계에서 `executable=false`로 명시한다. 대상 환경에서 필요한 adapter가 `requires_setup` 또는 `unsupported`인데도 완전 자동화가 가능하다고 표시하지 않는다. 특히 임의 기존 파일에 대한 원자적 조건부 덮어쓰기는 이번 strict job backend의 지원 범위에 없다.

## 범위와 적용

기존 protocol 2, session 문서, batch 동작을 유지하는 추가 설계다. 공개 API·저장 schema·등록 설정 변경은 별도 구현 변경 단위로 명시했다. 이 패키지를 준비한 사실이 그러한 변경을 저장소에 적용했다는 의미는 아니다.

구현 시 확인은 변경 지점에 필요한 L1–L3에서 충분한 단계까지만 수행한다. 전체 suite·E2E·CI·실기기 전수 검증은 자동 실행 계획에 넣지 않았다. 실제 결과가 없는 테스트 성공이나 live 지원을 기록하지 않는다.
