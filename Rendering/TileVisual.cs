using System.Drawing;

namespace OpenWigiDash.SmartLifePlugin.Rendering;

/// <summary>Como o tile se organiza.</summary>
public enum TileLayout
{
    /// <summary>Rótulo em cima, valor grande no meio, detalhe ou barra embaixo (Small); ícone redondo à esquerda (Wide).</summary>
    Standard,
    /// <summary>Sensor: temperatura e umidade, empilhadas no Small e lado a lado no Wide.</summary>
    Sensor,
    /// <summary>Sem conexão ou sem dispositivo: ícone apagado, ponto de estado e o motivo.</summary>
    Offline,
    /// <summary>Ícone do catálogo: o ícone no meio e o nome curto embaixo, igual em todos os widgets.</summary>
    Catalog,
}

/// <summary>Um valor do sensor: ícone, número e unidade (ex.: termômetro, "23,5", "°C").</summary>
public sealed record Reading(SlIcon Icon, string Value, string Unit);

/// <summary>
/// O que um tile mostra, sem desenho. As instâncias montam isto a partir do estado da Tuya; o
/// <see cref="TileRenderer"/> desenha. Os testes conferem isto em qualquer sistema (o desenho só roda no Windows).
/// </summary>
public sealed record TileVisual(SlIcon Icon)
{
    public TileLayout Layout { get; init; } = TileLayout.Standard;

    /// <summary>Rótulo pequeno em maiúsculas no topo (o nome do dispositivo).</summary>
    public string? Caption { get; init; }

    /// <summary>A informação principal: Ligada, 23 °C, 60%.</summary>
    public string? Big { get; init; }

    /// <summary>Valor grande apagado (ex.: "Desligada").</summary>
    public bool BigDim { get; init; }

    /// <summary>Linha de baixo, apagada (ex.: "Frio · vento automático").</summary>
    public string? Detail { get; init; }

    /// <summary>Texto curto embaixo do ícone no Mini.</summary>
    public string? MiniText { get; init; }

    /// <summary>Cor do estado: tinge o fundo, o rótulo e o ícone. <c>null</c> = repouso (grafite).</summary>
    public Color? Accent { get; init; }

    /// <summary>Barra embaixo de 0 a 1 (brilho), na cor do <see cref="Accent"/>.</summary>
    public double? Level { get; init; }

    /// <summary>"+" e "−" na coluna da direita (brilho, temperatura do ar).</summary>
    public bool Steps { get; init; }

    /// <summary>Ícone cortado (desligado sem cor, dispositivo offline).</summary>
    public bool Slashed { get; init; }

    /// <summary>Leituras do layout <see cref="TileLayout.Sensor"/>.</summary>
    public IReadOnlyList<Reading>? Readings { get; init; }

    /// <summary>Ponto de estado no Offline (vermelho = erro, azul = conectando, amarelo = falta configurar).</summary>
    public Color? StatusDot { get; init; }

    /// <summary>Barra branca embaixo enchendo durante o long-press (0..1).</summary>
    public double? Press { get; init; }
}

/// <summary>Cores dos tiles. O fundo é sempre grafite: a tela é escura.</summary>
public static class TilePalette
{
    public static readonly Color Background = Color.FromArgb(0x14, 0x16, 0x1B);
    public static readonly Color Ink = Color.FromArgb(0xEE, 0xF0, 0xF4);
    public static readonly Color Dim = Color.FromArgb(0x8B, 0x93, 0xA3);
    public static readonly Color Faint = Color.FromArgb(0x4A, 0x50, 0x5C);
    public static readonly Color IconRest = Color.FromArgb(0xC6, 0xCB, 0xD5);
    public static readonly Color Panel = Color.FromArgb(0x1D, 0x20, 0x27);
    /// <summary>Luz acesa em branco (amarelo quente).</summary>
    public static readonly Color Lamp = Color.FromArgb(0xF5, 0xC0, 0x4A);
    /// <summary>Tomada e interruptor ligados.</summary>
    public static readonly Color On = Color.FromArgb(0x30, 0xC4, 0x8D);
    public static readonly Color Cool = Color.FromArgb(0x4C, 0x8D, 0xFF);
    public static readonly Color Heat = Color.FromArgb(0xF5, 0x7C, 0x34);
    public static readonly Color Error = Color.FromArgb(0xE5, 0x48, 0x4D);
    public static readonly Color Warn = Color.FromArgb(0xF5, 0xA5, 0x24);
    /// <summary>Azul do Smart Life: comando livre e o símbolo do fundo.</summary>
    public static readonly Color Brand = Color.FromArgb(0x1F, 0x7E, 0xFF);

    /// <summary>A cor misturada ao grafite (o "tom" do fundo de um estado).</summary>
    public static Color Tint(Color color, double amount) => Blend(Background, color, amount);

    public static Color Blend(Color a, Color b, double t) => Color.FromArgb(
        (int)Math.Round(a.R + (b.R - a.R) * t), (int)Math.Round(a.G + (b.G - a.G) * t), (int)Math.Round(a.B + (b.B - a.B) * t));

    /// <summary>Cor de um HSV da Tuya (h 0–360, s e v 0–1000).</summary>
    public static Color FromHsv(double h, double s, double v)
    {
        h = ((h % 360) + 360) % 360;
        s = Math.Clamp(s / 1000, 0, 1);
        v = Math.Clamp(v / 1000, 0, 1);
        // Brilho baixo deixaria a cor quase preta no tile: a cor mostra o matiz, o brilho vai na barra.
        v = Math.Max(v, 0.85);
        var c = v * s;
        var x = c * (1 - Math.Abs(h / 60 % 2 - 1));
        var m = v - c;
        var (r, g, b) = (int)(h / 60) switch
        {
            0 => (c, x, 0d),
            1 => (x, c, 0d),
            2 => (0d, c, x),
            3 => (0d, x, c),
            4 => (x, 0d, c),
            _ => (c, 0d, x),
        };
        return Color.FromArgb((int)Math.Round((r + m) * 255), (int)Math.Round((g + m) * 255), (int)Math.Round((b + m) * 255));
    }
}
