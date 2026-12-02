# Пилотная разметка помещений поверх PTv3

Линейный классификатор обучен на признаках замороженного PTv3 ScanNet-20 и геометрии поверхности. На валидации удалось подобрать порог только для класса «Потолок». Пилот запускается отдельным скриптом.

## Результаты

- 11 комнат для обучения, 5 для выбора параметров, 6 для теста. Облака и эталонные метки взяты из [SceneNN](https://github.com/hkust-vgd/scenenn#license). Список комнат и результаты по классам приведены в [metrics.json](metrics.json).
- Проверка высоты и наклона поверхности дала 454 совпадения из 567 размеченных точек потолка и 19 лишних предложений. Потолок был размечен в одной комнате из шести.
- На трёх дополнительных комнатах получено 418 ложных меток потолка среди 7 067 размеченных точек. Экраны и доски не прошли проверку порога. [Дополнительная проверка](additional-metrics.json)

В `scene-head-pilot.npz` лежат параметры этого обучающего прогона. SceneNN предназначен для учебного и исследовательского использования. Авторы просят отдельно согласовывать коммерческое применение набора. Исходные сканы и цветные облака в пакет не входят. Базовые [веса PTv3](https://huggingface.co/Pointcept/PointTransformerV3) скачиваются по зафиксированной ревизии с проверкой SHA-256.

## Запуск

Из корня проекта в PowerShell с Python 3.12:

```powershell
python -m venv .\artifacts\scene-training\.venv
$scenePython = '.\artifacts\scene-training\.venv\Scripts\python.exe'
& $scenePython -m pip install -r .\scripts\scene-ai-pilot\requirements.txt
& $scenePython -B .\scripts\scene-ai-pilot\fit_head.py --predict --scan 'C:\path\to\scan.ply'
& $scenePython -B .\scripts\scene-ai-pilot\preview.py
```

Входной файл — цветной двоичный PLY с координатами в метрах и осью Z вверх. Первый прогноз требует около 555 МБ для базового чекпойнта. Цветной `scene-semantic-pilot.ply`, сравнение `comparison.png` и статистика прогноза сохраняются в локальной папке `artifacts/scene-training/private-scan-preview`. Цветной PLY можно открыть в SubTerra. Жёлтые точки — предложения потолка, которые нужно проверить.

Для воспроизведения обучения и дополнительной проверки:

```powershell
& $scenePython -B .\scripts\scene-ai-pilot\prepare_scenenn.py
& $scenePython -B .\scripts\scene-ai-pilot\fit_head.py
& $scenePython -B .\scripts\scene-ai-pilot\prepare_scenenn.py 041 080 092
& $scenePython -B .\scripts\scene-ai-pilot\fit_head.py --evaluate 041 080 092
```

Скрипт подготовки переносит измеренный RGB из отдельных цветных мешей. Цвет разметки SceneNN в признаки модели не попадает. Повторное обучение сохраняет новый пакет в `artifacts/scene-training/scene-head-pilot.npz`. Чтобы применить его отдельно, передайте этот путь через `--head`.
