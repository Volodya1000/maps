"""Create a Russian PDF about the bundled fixed, invented two-line geometry control."""

import argparse
import json
import tempfile
from pathlib import Path
from xml.sax.saxutils import escape

from PIL import Image as Raster
from PIL import ImageFont
from reportlab.lib import colors
from reportlab.lib.enums import TA_LEFT
from reportlab.lib.pagesizes import A4
from reportlab.lib.styles import ParagraphStyle
from reportlab.pdfbase import pdfmetrics
from reportlab.pdfbase.ttfonts import TTFont
from reportlab.platypus import (
    Image,
    PageBreak,
    Paragraph,
    SimpleDocTemplate,
    Spacer,
    Table,
    TableStyle,
)

from tools.expert_validation import synthetic
from tools.expert_validation.cartography import (
    divergence_zones,
    nearby_features,
    render_map,
)
from tools.expert_validation.geometry import compare_routes

WIDTH = A4[0] - 94
INK = "#183240"
MUTED = "#405a66"
TEAL = "#11665e"
PAPER = "#f2f6f4"
TITLE = "Сопоставление линий"
SOURCE = "Синтетический пример · вымышленные линии и объекты"


def _register_fonts():
    for name, candidates in [
        ("Study", ("DejaVuSans.ttf", "arial.ttf", "LiberationSans-Regular.ttf")),
        (
            "StudyBold",
            ("DejaVuSans-Bold.ttf", "arialbd.ttf", "LiberationSans-Bold.ttf"),
        ),
    ]:
        for candidate in candidates:
            try:
                font = ImageFont.truetype(candidate, 12)
            except OSError:
                continue
            pdfmetrics.registerFont(TTFont(name, str(font.path)))
            break
        else:
            raise RuntimeError(
                "Install DejaVu Sans, Arial or Liberation Sans with bold faces"
            )


def _paragraph(text, *, size=10.5, leading=None, color=INK, bold=False, after=6):
    style = ParagraphStyle(
        "text",
        fontName="StudyBold" if bold else "Study",
        fontSize=size,
        leading=leading or 1.43 * size,
        textColor=colors.HexColor(color),
        spaceAfter=after,
        alignment=TA_LEFT,
        splitLongWords=True,
    )
    return Paragraph(escape(str(text)), style)


def _heading(text):
    return _paragraph(text, size=23, leading=28, bold=True, after=10)


def _section(text):
    return _paragraph(text, size=13, leading=17, bold=True, after=7)


def _number(value, digits=1):
    if value is None:
        return "—"
    return f"{value:,.{digits}f}".replace(",", " ").replace(".", ",")


def _table(headers, rows, fractions):
    data = [
        [_paragraph(x, size=8.2, bold=True, after=0, color="#ffffff") for x in headers]
    ]
    data += [
        [_paragraph(x, size=9.0, leading=12, after=0) for x in row] for row in rows
    ]
    table = Table(
        data, colWidths=[x * WIDTH for x in fractions], repeatRows=1, hAlign="LEFT"
    )
    table.setStyle(
        TableStyle(
            [
                ("BACKGROUND", (0, 0), (-1, 0), colors.HexColor(INK)),
                (
                    "ROWBACKGROUNDS",
                    (0, 1),
                    (-1, -1),
                    [colors.HexColor("#f1f5f3"), colors.white],
                ),
                ("VALIGN", (0, 0), (-1, -1), "MIDDLE"),
                ("LEFTPADDING", (0, 0), (-1, -1), 6),
                ("RIGHTPADDING", (0, 0), (-1, -1), 6),
                ("TOPPADDING", (0, 0), (-1, -1), 5),
                ("BOTTOMPADDING", (0, 0), (-1, -1), 5),
            ]
        )
    )
    return table


def _figure(path, max_height=426):
    with Raster.open(path) as image:
        scale = min(WIDTH / image.width, max_height / image.height)
        return Image(
            str(path),
            width=image.width * scale,
            height=image.height * scale,
            hAlign="CENTER",
        )


def _furniture(canvas, document):
    width, height = A4
    canvas.saveState()
    canvas.setStrokeColor(colors.HexColor("#c7d5d3"))
    canvas.line(47, height - 40, width - 47, height - 40)
    canvas.line(47, 40, width - 47, 40)
    canvas.setFont("StudyBold", 8)
    canvas.setFillColor(colors.HexColor(TEAL))
    canvas.drawString(47, height - 31, "ГЕОМЕТРИЯ МАРШРУТОВ")
    canvas.setFont("Study", 8.5)
    canvas.setFillColor(colors.HexColor(MUTED))
    canvas.drawRightString(width - 47, height - 31, "Синтетический пример")
    canvas.drawString(47, 26, "Фиксированная контрольная сцена")
    canvas.drawRightString(width - 47, 26, str(document.page))
    canvas.restoreState()


def _read_control(work, output_dir, verify_dll):
    # The scene and observations may only originate in this invocation's fixture generator.
    # There is deliberately no report reader entry point for external studies.
    if verify_dll is None:
        synthetic.create_fixture(work)
        names = synthetic.REFERENCE_NAMES
        routes = {names[key]: points for key, points in synthetic.REFERENCES.items()}
        (source, original), (target, comparison) = routes.items()
        panels = [(source, [(target, compare_routes(original, comparison))])]
        return work / "package/geodata.sqlite", routes, panels, None
    run_dir = synthetic.run(verify_dll, output_dir)
    report = json.loads((run_dir / "report.json").read_text(encoding="utf-8"))
    routes = {
        reference["name"]: reference["points"] for reference in report["references"]
    }
    by_ordinal = {}
    for alt in report["search"]["alternatives"]:
        name = f"В{alt['ordinal']} · {alt['name']}"
        by_ordinal[alt["ordinal"]] = name
        routes[name] = alt["points"]
    panels = [
        (
            ref["name"],
            [
                (by_ordinal[comp["ordinal"]], comp["metrics"])
                for comp in ref["comparisons"]
            ],
        )
        for ref in report["references"]
    ]
    return run_dir / "package/geodata.sqlite", routes, panels, report


def _overview(story, work, db, routes, panels, report):
    story.extend(
        [
            _heading(TITLE),
            _paragraph(
                "Как измеряются длина, близость и порядок обхода двух линий",
                size=14,
                color=TEAL,
                after=12,
            ),
        ]
    )
    if report is None:
        intro = (
            "Вокруг вымышленного прямоугольного здания проведены две ломаные с общими концами. "
            "Северная проходит с одной стороны здания, южная — с другой. Здесь сопоставлены две "
            "заданные геометрии. Производственный поиск в этой версии примера не запускался."
        )
    else:
        search = report["search"]
        intro = (
            "Две заданные линии огибают вымышленное здание. На той же искусственной карте "
            "производственный Verify получил только их общие начало и конец. "
            f"Статус поиска: {search['status']}. Получено вариантов: {len(search['alternatives'])}. "
            f"Время процесса: {_number(search['wallMilliseconds'] / 1000, 2)} с."
        )
        if search.get("error"):
            intro += f" Причина: {search['error'].get('reason', 'не указана')}."
    story.append(_paragraph(intro))
    rows = []
    for source, variants in panels:
        if variants:
            target, metrics = min(
                variants,
                key=lambda item: (
                    item[1]["expert_to_automatic"]["mean_m"]
                    + item[1]["automatic_to_expert"]["mean_m"],
                    item[1]["hausdorff_m"],
                ),
            )
            rows.append(
                [
                    source,
                    target,
                    _number(metrics["absolute_length_difference_m"]),
                    _number(
                        (
                            metrics["expert_to_automatic"]["mean_m"]
                            + metrics["automatic_to_expert"]["mean_m"]
                        )
                        / 2
                    ),
                ]
            )
    if rows:
        story.append(
            _table(
                [
                    "Линия отсчёта",
                    "Ближайший вариант",
                    "Разница длин, м",
                    "Среднее двух направлений, м",
                ],
                rows,
                [0.26, 0.28, 0.20, 0.26],
            )
        )

    story.append(Spacer(1, 10))
    image = work / "overview.png"
    render_map(db, routes, routes, image, title="Общий вид", attribution=SOURCE)
    story.extend(
        [
            _figure(image),
            Spacer(1, 6),
            _paragraph(
                "На рисунке показаны все линии контроля и объект условной подложки. "
                "Общая пара концов позволяет сравнить форму и длину пути между ними.",
                size=9.6,
                color=MUTED,
            ),
        ]
    )

    if report:
        for alternative in report["search"]["alternatives"]:
            reference_name = synthetic.REFERENCE_NAMES.get(
                alternative.get("closestReferenceId")
            )
            if reference_name:
                story.append(
                    _paragraph(
                        f"В{alternative['ordinal']} геометрически ближе к линии «{reference_name}». "
                        f"Совпадение конечных точек: {'да' if alternative['endpointMatch'] else 'нет'}. "
                        f"Пересечение прямоугольника: {'да' if alternative['intersectsObstacle'] else 'нет'}.",
                        bold=True,
                        size=10,
                    )
                )


def _metric_page(story, source, pairs, report):
    story.extend(
        [
            PageBreak(),
            _heading("Геометрические измерения"),
            _paragraph(
                f"Линия отсчёта — {source}. Все значения расстояний в таблицах приведены в метрах.",
                size=11.5,
                color=TEAL,
            ),
        ]
    )
    if not pairs:
        story.append(
            _paragraph(
                "Для этой линии поиск не вернул геометрию. Парные метрики отсутствуют."
            )
        )
        return
    story.append(_section("Длина и форма"))
    lengths, deviations, corridors = [], [], []
    for index, (target, metrics) in enumerate(pairs, 1):
        label = f"{index}"
        story.append(_paragraph(f"{label}. {target}", size=10, after=3))
        relative = metrics["relative_length_difference"]
        lengths.append(
            [
                label,
                _number(metrics["expert_length_m"]),
                _number(metrics["automatic_length_m"]),
                _number(metrics["absolute_length_difference_m"]),
                _number(relative * 100 if relative is not None else None),
                _number(metrics["hausdorff_m"]),
                _number(metrics["frechet_m"]),
            ]
        )
        for direction, key in [
            ("И → В", "expert_to_automatic"),
            ("В → И", "automatic_to_expert"),
        ]:
            record = metrics[key]
            deviations.append(
                [
                    label,
                    direction,
                    *[
                        _number(record[field])
                        for field in ("mean_m", "median_m", "p95_m", "max_m")
                    ],
                ]
            )
            corridors.append(
                [
                    label,
                    direction,
                    *[
                        _number(100 * record["overlap_fraction"][str(n)])
                        for n in (10, 25, 50)
                    ],
                ]
            )
    story.extend(
        [
            Spacer(1, 4),
            _table(
                ["Вар.", "Исход.", "Вариант", "|Δ|", "|Δ|, %", "Хаусдорф", "Фреше"],
                lengths,
                [0.07, 0.15, 0.15, 0.14, 0.14, 0.17, 0.18],
            ),
            Spacer(1, 8),
            _paragraph(
                "Длины — суммы сегментов по эллипсоиду WGS84. Процент разницы отнесён к длине исходной. "
                "Хаусдорф берёт больший из двух направленных максимумов. Дискретное расстояние Фреше "
                "учитывает порядок прохождения линий.",
                size=9.5,
            ),
            _section("Отклонения до другой линии"),
            _table(
                ["Вар.", "Направление", "Среднее", "Медиана", "P95", "Макс."],
                deviations,
                [0.08, 0.23, 0.18, 0.18, 0.16, 0.17],
            ),
            Spacer(1, 7),
            _paragraph(
                "И → В измеряется от исходной линии до варианта. В → И меняет линии местами. "
                "P95 показывает расстояние, в которое укладываются 95 % выборки.",
                size=9.5,
            ),
            _section("Доля длины в коридоре, %"),
            _table(
                ["Вар.", "Направление", "До 10 м", "До 25 м", "До 50 м"],
                corridors,
                [0.08, 0.29, 0.21, 0.21, 0.21],
            ),
            Spacer(1, 7),
        ]
    )
    steps = [
        m["sampling"][direction]["actual_step_m"]
        for _, m in pairs
        for direction in ("expert", "automatic")
    ]
    story.append(
        _paragraph(
            f"Расстояния измерены в общей азимутальной эквидистантной проекции. Середины равноотстоящих "
            f"интервалов дают оценки среднего, процентилей и долей длины. Максимумы также учитывают "
            f"исходные вершины. Фактический шаг в этих парах: {_number(min(steps), 2)}–{_number(max(steps), 2)} м.",
            size=9.5,
        )
    )
    if report:
        ref = next(item for item in report["references"] if item["name"] == source)
        story.append(
            _paragraph(
                f"Ближайший вариант по правилу исследования: В{ref['bestAlternativeOrdinal']}.",
                size=9.5,
            )
        )


def _pair_detail(routes, source, target):
    zones = divergence_zones(
        routes[source],
        routes[target],
        threshold_metres=0.01,
        spacing_metres=2,
        separation_metres=25,
        limit=1,
    )
    layers = {source: routes[source], target: routes[target]}
    if not zones:
        return None, layers, routes, None
    zone = zones[0]
    tip, foot = zone["point"], zone["nearestPoint"]
    center = ((tip[0] + foot[0]) / 2, (tip[1] + foot[1]) / 2)
    connector = {"Измеренный отрезок": [tip, foot]}
    return (
        zone,
        layers | connector,
        routes | connector,
        (center, max(45, zone["gapMetres"] * 0.62)),
    )


def _save_control_maps(db, routes, panels, directory):
    # Only ordinal indices enter filenames. All unzoomed layers use the same
    # reference collection for their scale, frame centre and palette.
    references = {name: routes[name] for name, _ in panels}
    automatic = {
        name: points for name, points in routes.items() if name not in references
    }

    def save(stem, title, layers):
        render_map(
            db,
            layers,
            routes,
            directory / f"{stem}.png",
            title=title,
            attribution=SOURCE,
        )

    save("combined", "Все линии контрольной сцены", routes)
    save("references", "Исходные линии", references)
    if automatic:
        save("automatic", "Варианты Verify", automatic)
    for ref_index, (source, pairs) in enumerate(panels, 1):
        stem = f"reference-{ref_index}"
        save(stem, "Исходная линия", {source: routes[source]})
        for alternative_index, (target, _) in enumerate(pairs, 1):
            pair = f"{stem}-alternative-{alternative_index}"
            save(
                pair,
                "Сравнение двух линий",
                {source: routes[source], target: routes[target]},
            )
            zone, layers, refs, zoom = _pair_detail(routes, source, target)
            if zone:
                render_map(
                    db,
                    layers,
                    refs,
                    directory / f"{pair}-zoom.png",
                    title=f"Наибольшее отклонение · {_number(zone['gapMetres'])} м",
                    zoom=zoom,
                    attribution=SOURCE,
                )


def _detail(story, work, db, routes, panels, report):
    source, variants = panels[0]
    if variants:
        target = max(variants, key=lambda x: x[1]["hausdorff_m"])[0]
    else:
        source, target = tuple(routes)[:2]
    zone, layers, refs, zoom = _pair_detail(routes, source, target)
    story.extend(
        [
            PageBreak(),
            _heading("Один участок крупнее"),
            _paragraph(
                f"Пара для увеличения: {source} и {target}.", size=11.5, color=TEAL
            ),
        ]
    )
    if zone:
        witness_source = (
            source if zone["direction"] == "expertToAlternative" else target
        )
        story.append(
            _paragraph(
                f"Из точки на линии «{witness_source}» до ближайшей точки другой линии — {_number(zone['gapMetres'])} м. "
                "Цветной отрезок соединяет точки замера; он показывает расстояние между линиями.",
                size=10,
            )
        )
    else:
        story.append(
            _paragraph(
                "При шаге до 2 м не обнаружено отклонения ≥ 0,01 м. Показан общий участок линий."
            )
        )
    image = work / "detail.png"
    render_map(
        db,
        layers,
        refs,
        image,
        title="Фрагмент контрольной сцены",
        zoom=zoom,
        attribution=SOURCE,
    )
    story.extend(
        [
            _figure(image, max_height=370),
            Spacer(1, 6),
            _section("Синтетические объекты"),
        ]
    )
    evidence = nearby_features(
        db,
        zone["point"] if zone else routes[source][0],
        radius_metres=350,
        limit=3,
    )
    if evidence:
        for feature in evidence:
            story.append(
                _paragraph(
                    f"{feature['kind']} · {feature['sourceId']} · объект {feature['featureId']} · "
                    f"{_number(feature['distanceMetres'])} м от исходной точки замера.",
                    size=9.5,
                )
            )
    else:
        story.append(
            _paragraph(
                "В радиусе 350 м от точки замера объекты вымышленной карты не найдены.",
                size=9.5,
            )
        )
    story.append(
        _paragraph(
            "Расстояние до объекта описывает окружение точки. Совпадение линий и близость к зданию "
            "сами по себе не объясняют выбор направления. Контроль демонстрирует измерение на одной "
            "вымышленной сцене; перенос выводов на реальную местность требует отдельных данных.",
            size=9.5,
            color=MUTED,
        )
    )


def _provenance(story, report):
    provenance = report["provenance"]
    search = report["search"]
    story.extend(
        [
            PageBreak(),
            _heading("Воспроизводимость"),
            _paragraph(
                "Фиксированная сцена и запуск производственного поиска",
                size=12,
                color=TEAL,
            ),
        ]
    )
    rows = [
        ("Сцена", report["fixtureId"]),
        ("Идентификатор запуска", report["runId"]),
        ("Статус Verify", search["status"]),
        ("Внутреннее время Verify, мс", _number(search.get("elapsedMilliseconds"), 0)),
        ("Время всего процесса, мс", _number(search["wallMilliseconds"], 0)),
        (
            "Пиковая память процесса, МиБ",
            _number(
                search["peakWorkingSetBytes"] / 2**20
                if search.get("peakWorkingSetBytes") is not None
                else None
            ),
        ),
        ("Коммит сборки", provenance["binaryCommit"]),
        ("Коммит исследовательского кода", provenance["checkoutSha"]),
        ("SHA-256 Verify", provenance["verifyDllSha256"]),
        ("SHA-256 синтетической карты", provenance["databaseSha256"]),
    ]
    story.extend(
        [
            _table(["Поле", "Значение"], rows, [0.38, 0.62]),
            Spacer(1, 14),
            _section("Настройки поиска"),
            _table(
                ["Параметр", "Значение"],
                list(report["routingOptions"].items()),
                [0.62, 0.38],
            ),
            Spacer(1, 12),
            _paragraph(
                "Варианты перечислены в порядке ответа Verify. Для выбора ближайшего "
                "сравниваются средние расстояния двух направлений, затем Хаусдорф, затем порядковый номер. "
                "Это правило геометрического сравнения заданных линий.",
                size=10,
            ),
        ]
    )


def create_synthetic_report(output: Path, verify_dll: Path | None = None) -> Path:
    """Create the built-in example. Optional Verify runs only on the fixed synthetic fixture."""
    output = Path(output)
    output.mkdir(parents=True, exist_ok=True)
    destination = output / "synthetic-report.pdf"
    _register_fonts()
    with tempfile.TemporaryDirectory(dir=output, prefix=".synthetic-pdf-") as tmp:
        work = Path(tmp)
        db, routes, panels, report = _read_control(work, output, verify_dll)
        story = []
        _overview(story, work, db, routes, panels, report)
        for source, pairs in panels:
            _metric_page(story, source, pairs, report)
        _detail(story, work, db, routes, panels, report)
        if report:
            _provenance(story, report)
        temporary_pdf = work / "document.pdf"
        doc = SimpleDocTemplate(
            str(temporary_pdf),
            pagesize=A4,
            leftMargin=41,
            rightMargin=41,
            topMargin=53,
            bottomMargin=50,
            title=TITLE + " · Синтетический пример",
            author="Контроль геометрии",
            pageCompression=1,
        )
        doc.build(story, onFirstPage=_furniture, onLaterPages=_furniture)
        if report:
            maps = work / "maps"
            _save_control_maps(db, routes, panels, maps)
            maps.rename(db.parent.parent / "maps")
        temporary_pdf.replace(destination)
    return destination


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument(
        "--verify-dll",
        type=Path,
        help="Run only the fixed, invented control with the production Verify DLL.",
    )
    args = parser.parse_args(argv)
    create_synthetic_report(args.output, args.verify_dll)


if __name__ == "__main__":
    main()
