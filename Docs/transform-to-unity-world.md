# Landmark → Unity World 좌표 변환

## 원본 데이터와 표시 좌표

`HandWorldLandmarkElement`와 `PoseWorldLandmarkElement`는 **MediaPipe 월드 랜드마크 원본(미터)**이다.
Unity 씬 좌표가 아니다. 브리지와 프로바이더는 XYZ를 그대로 복사하며, 외부 소비자가 가공할 수 있도록 원본 버퍼를 유지한다.
정규화 버퍼와 같은 대상·포인트 인덱스를 사용한다. Hand/Pose 및 Holistic의 해당 부위에 적용되며 Face에는 월드 출력이 없다.
Face는 대신 52개 blendshape score를 `FaceBlendshapeElement` 버퍼(얼굴당 52개)로 전달한다.

`ModelWorldMapping.ToUnity(x, y, z)`는 바로 선 비반전 영상 기준으로 y만 뒤집는다.
Unity 로컬 축은 오른쪽·위·전방(+z는 카메라에서 멀어지는 방향)이다. 원점과 미터 단위는 유지한다.
`ToUnity`는 입력 방향을 보정하지 않는다. Unity 6000.7의 [`GetPixels32`](https://docs.unity3d.com/6000.7/Documentation/ScriptReference/WebCamTexture.GetPixels32.html)는 텍스처 왼쪽 아래부터 읽고, [`videoVerticallyMirrored`](https://docs.unity3d.com/6000.7/Documentation/ScriptReference/WebCamTexture-videoVerticallyMirrored.html)는 텍스처의 상하 반전 여부를 나타낸다. `WebcamFrameProvider`는 영상의 맨 위 행부터 제출한다.

Logitech StreamCam 1대(1920×1080, `videoVerticallyMirrored=false`, `videoRotationAngle=0`)에서 한 손씩 어깨 위로 들어 좌우 판정을 확인했다. 판별하지 못한 프레임을 제외하고 Hand, Pose, Holistic Pose, Holistic Hand의 정답률을 비교했다. 오른손 정답률은 11.7–15.5%에서 84.5–85.0%로, 왼손 정답률은 0%에서 100%로 올랐다. `true`는 자동 테스트와 공개 사진으로만 확인했다. 실제 장치에서 `true`인 경우와 카메라가 회전된 경우는 확인하지 않았다.

거울 표시는 변환한 복사본에만 `point.x = -point.x;`를 적용한다. 로컬 원점 기준 반사라 손의 방향성도 바뀐다.
영상 픽셀에 맞추려면 아래의 별도 표시 경로를 쓴다.

## 1. 배경 매핑과 카메라 투영

`WebcamBackgroundRenderer`가 Quad와 UV 크롭·반전을 소유하고 `LandmarkOverlayMapping`에 다음 값을 발행한다.

- Quad 중심 `Origin`, 전체 너비·높이 벡터 `AxisX`, `AxisY`, 카메라 전방 `Forward`
- UV scale/offset, 제출 이미지의 `Flipped`
- `CameraPosition`, `NearClipPlane`, `IsPerspective`

정규화 좌표를 배경 평면의 위치로 바꾸는 식은 다음과 같다.

```text
u = (x - UvOffsetX) / UvScaleX
v = ((Flipped ? 1 - y : y) - UvOffsetY) / UvScaleY
plane = Origin + (u - 0.5) * AxisX + (v - 0.5) * AxisY
```

`videoVerticallyMirrored`가 `false`일 때만 제출 배열의 행 순서를 뒤집고 `Flipped`를 1로 설정한다. 배경 UV는 `true`일 때만 상하로 뒤집는다.
`videoRotationAngle`을 이용한 90°/270° 보정은 아직 지원하지 않는다.

`MapWithDepth(x, y, depth, mapping)`는 평면 위치를 **같은 화면 픽셀에 투영되는 위치**로 이동한다.
2D 오버레이 전용이며 점별 근접 클리핑을 포함한다.

```text
planeDepth = dot(plane - CameraPosition, Forward)
offset = depth - 0.05
// 근접 클리핑을 넘지 않도록 offset 하한을 적용한다.
원근: position = CameraPosition + (plane - CameraPosition) * (1 + offset / planeDepth)
직교: position = plane + Forward * offset
```

`MapShapePreserving(x, y, depth, mapping)`은 3D 형태 보존용이다. 영상 XY는 배경 평면에
그대로 두고 깊이만 전방으로 이동한다 (`plane + Forward * (depth - 0.05)`).
점마다 광선을 따라 확대하지 않으므로 관절 각도·구간 비율이 깨지지 않으며,
점별 근접 클리핑도 하지 않는다. 정확한 픽셀 겹침이 필요하면 2D 경로를 쓴다.

## 2. 표시용 깊이

```text
imageSize = (정규화 X 범위 * |AxisX| / UvScaleX,
             정규화 Y 범위 * |AxisY| / UvScaleY)
scale = length(imageSize) / length(월드 XY 범위)
span = 대상의 최대 worldZ - 최소 worldZ
scale * span > 배경 평면 깊이 * 0.25이면 scale = 배경 평면 깊이 * 0.25 / span
relativeZ = worldZ - 대상의 최대 worldZ
표시 깊이 = filteredRelativeZ * scale
```

- 고정 배율(손 ×4, 포즈 ×1)을 제거했다. 영상상의 대상 크기·Quad 크기·크롭에 따라 깊이 배율이 달라진다.
- 월드 XY 범위가 퇴화하면 깊이 배율은 0이다. 단안 추론 결과로 배율을 정할 수 없을 때 깊이를 임의로 증폭하지 않는다.
- 대상 깊이 범위 상한(`MaxTargetDepthFraction = 0.25`)은 카메라에 붙는 폭주를 막는다.
  상한 적용은 균일 배율 축소라 형태를 찌그러뜨리지 않으며, 점별 근접 클리핑으로 대체하지 않는다.
- 최대 Z를 기준으로 빼므로 모든 점이 배경 앞에 배치된다. 작은 Z가 더 카메라 쪽이며, 불투명 배경에 점이 가려지는 것을 방지한다.
- 월드 원점을 일괄 이동해도 표시 결과는 변하지 않는다. 손목/고관절 원점 가정은 필요 없다.

## 3. 필터와 시간

`LandmarkFilterSystem`은 정규화 이미지 XYZ와 모델 world XYZ를 별도 상태로 필터링한다. 렌더러는 그 결과에서 영상 XY와 상대 world Z를 선택해 표시하며 필터를 다시 적용하지 않는다.
같은 결과 타임스탬프는 상태를 재전진시키지 않는다. epoch 변경·시간 역행·손실·재검출·대상 변경은 필터 계약에 따라 초기화한다. 2D/3D 표시 전환으로 서로 다른 좌표 공간의 상태를 섞지 않는다.
대상 연속성 토큰이 없으면 매 새 프레임 이력을 초기화한다. 연속성을 증명해 평활화하는 경우에도 움직이는 원본 영상에 대한 필터 지연은 남는다. 상세 계약은 패키지 README를 따른다.

매핑 발행은 `LateUpdate`, 렌더 시스템은 `SimulationSystemGroup`이다. 현재 구조에서 매핑 갱신에는 최대 한 프레임 지연이 있다.
원본 픽셀과 추론 결과의 시간 차이, 추론 오차, 깊이 배율의 프레임별 변화까지 제거하는 시간 동기화·카메라 보정 기능은 아니다.

## 4. 구현과 검증

- `Runtime/Ecs/Common/LandmarkOverlayMapping.cs`: 매핑 데이터, `Map`, `MapWithDepth`, 깊이 배율과 범위 집계.
- `Runtime/Ecs/Common/LandmarkFilterSystem.cs`: 렌더 독립 raw → filtered 처리.
- `Runtime/Ecs/Common/LandmarkRenderSystem.cs`: 필터 결과의 영상 XY + 상대 모델 world Z 표시.
- `Samples~/TrackingDemo/HandTracking/Scripts/WebcamBackgroundRenderer.cs`: Quad 배치와 카메라·UV 매핑 발행. 직교 카메라는 `orthographicSize`를 사용한다.
- `Tests/EditMode/LandmarkOverlayMappingTests.cs`: 원근/직교, 카메라 이동·회전, UV 크롭·반전, 깊이·근접 클리핑, 배율·퇴화 범위 회귀 검사.

시각적 결과는 미터 형상이 아닌 영상 정합용 3D 표현이다. 물리 연산이나 별도 3D 아바타에는 표시 좌표 대신 원본 월드 버퍼를 사용한다.
