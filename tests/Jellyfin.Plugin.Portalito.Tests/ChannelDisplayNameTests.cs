using Jellyfin.Plugin.Portalito.Channels;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

/// <summary>
/// Cleaning raw Xtream live-channel names for display: strip country prefixes, confusable glyphs, quality and
/// operator tags and decorations; fix in-word leetspeak; keep the brand, the channel number, source casing, and a
/// tidy "· CC QUALITY #op" suffix. Names below are synthetic examples of the decoration patterns (ScrubGuard-clean).
/// </summary>
public class ChannelDisplayNameTests
{
    [Theory]
    // country prefix + confusable + quality
    [InlineData("AR | E$PN 2 HD", "ESPN 2 · AR HD")]
    // names with a number keep it; a digit spelling a letter inside or at the end of a longer word is read
    [InlineData("││D@ZN F1 HD", "DAZN F1 · HD")]
    [InlineData("VH1", "VH1")]
    [InlineData("TV3 de Cataluna", "TV3 de Cataluna")]
    [InlineData("PE | L1G4 1 M4X HD", "LIGA 1 MAX · PE HD")]
    [InlineData("¢@NAL 5 FHD", "CANAL 5 · FHD")]
    [InlineData("?LA GRANJ@ VIP", "LA GRANJ VIP")]
    [InlineData("CANAL13", "CANAL13")]
    [InlineData("MX | TV10 HD", "TV10 · MX HD")]
    [InlineData("ESPN10", "ESPN10")]
    [InlineData("FOX1", "FOX1")]
    [InlineData("ANTENA3", "ANTENA3")]
    [InlineData("SP0RTS", "SPORTS")]
    [InlineData("TOP LATIN0", "TOP LATINO")]
    [InlineData("D4ZN1", "DAZN1")]
    [InlineData("SV| CL∆R0 $P0®TS", "CLARO SPORTS · SV")]
    [InlineData("AR ||**T.ŃT*SP0RTS FHD", "TNT SPORTS · AR FHD")]
    [InlineData("PE| R.P.P HD", "RPP · PE HD")]
    [InlineData("∆B.C", "AB C")]
    [InlineData("EU®0$P0RTS", "EUROSPORTS")]
    [InlineData("24/7 l M∆SH∆ ¥ EL 0S0", "24 7 l MASHA Y EL OSO")]
    [InlineData("C4NAL1", "CANAL1")]
    [InlineData("PE| E$PN 2 SD", "ESPN 2 · PE SD")]
    [InlineData("E$PN 3 SD", "ESPN 3 · SD")]
    // '+' kept, quality label normalized, highest wins
    [InlineData("CO | Win Sports+ 4K", "Win Sports+ · CO 4K")]
    [InlineData("CO | WIN SPORTS +  FHD", "WIN SPORTS+ · CO FHD")]
    // single-letter obfuscation collapses, symbol -> letter
    [InlineData("AR | T*Y*C SPORTS HD", "TYC SPORTS · AR HD")]
    [InlineData("AR | F⚽X SPORTS 1 HD", "FOX SPORTS 1 · AR HD")]
    // decorations dropped, '!' between letters -> I
    [InlineData("CR | ¥!GO SPORTS HD ⭐", "YIGO SPORTS · CR HD")]
    // in-word leet fixed, standalone number kept
    [InlineData("PE| G⚽L P3RU  HD", "GOL PERU · PE HD")]
    [InlineData("PE | L1GA 1 M4X HD", "LIGA 1 MAX · PE HD")]
    // operator index kept as a distinguishing suffix
    [InlineData("CL | *T*N*T SPORTS HD / OP / 04", "TNT SPORTS · CL HD #4")]
    [InlineData("MX | TUDN OP 2", "TUDN · MX #2")]
    // a lowercase l/i between two capitals is a disguised 'I'
    [InlineData("DAZN LlGA OP 1", "DAZN LIGA · #1")]
    // lone-letter pipe, 3-letter country folds to 2
    [InlineData("ECU: EL CANAL DEL FUTBOL", "EL CANAL DEL FUTBOL · EC")]
    // already-clean names: parenthesized resolution becomes the suffix, rest preserved
    [InlineData("beIN Sports XTRA en Espanol (1080p)", "beIN Sports XTRA en Espanol · 1080p")]
    [InlineData("BAND SPORTS HD", "BAND SPORTS · HD")]
    [InlineData("COMBATE SD", "COMBATE · SD")]
    public void Cleans_decorated_names(string raw, string expected)
        => Assert.Equal(expected, ChannelDisplayName.Clean(raw));

    [Theory]
    // nothing meaningful survives: keep the original rather than show a blank
    [InlineData("#2")]
    [InlineData("# 3")]
    public void Keeps_the_original_when_nothing_survives(string raw)
        => Assert.Equal(raw, ChannelDisplayName.Clean(raw));

    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("   ", "")]
    public void Handles_empty_input(string? raw, string expected)
        => Assert.Equal(expected, ChannelDisplayName.Clean(raw));

    [Fact]
    public void Leaves_a_plain_name_unchanged()
        => Assert.Equal("Discovery Channel", ChannelDisplayName.Clean("Discovery Channel"));

    [Fact]
    public void Does_not_treat_a_leading_non_country_word_as_a_prefix()
        => Assert.Equal("DO IT TV", ChannelDisplayName.Clean("DO IT TV"));

    [Fact]
    public void Leaves_a_mixed_case_name_with_an_inner_i_alone()
        => Assert.Equal("Win Sports", ChannelDisplayName.Clean("Win Sports"));

    [Theory]
    // a glued number whose first digit is the disguised word's last letter
    [InlineData("L1G41", "LIGA1")]
    [InlineData("T3L35", "TELE5")]
    [InlineData("C1N34", "CINE4")]
    [InlineData("AZT3C47", "AZTEC47")]
    [InlineData("F0X31", "FOX31")]
    [InlineData("F0X01", "FOX01")]
    [InlineData("M4X04", "MAX04")]
    [InlineData("W1N30", "WIN30")]
    [InlineData("CL4RO40", "CLARO40")]
    [InlineData("L1G413", "LIGA13")]
    [InlineData("HB01", "HB01")]
    [InlineData("RADI01", "RADI01")]
    [InlineData("T3L3MUND01", "TELEMUND01")]
    [InlineData("PPV01", "PPV01")]
    [InlineData("UFC01", "UFC01")]
    [InlineData("HBO01", "HBO01")]
    [InlineData("MLB05 HD", "MLB05 · HD")]
    [InlineData("W1N10", "WIN10")]
    [InlineData("CL4RO10", "CLARO10")]
    [InlineData("M4X10", "MAX10")]
    // ...and real glued numbers stay
    [InlineData("CANAL13", "CANAL13")]
    [InlineData("TV10", "TV10")]
    [InlineData("TV01", "TV01")]
    [InlineData("LOS40", "LOS40")]
    [InlineData("C13", "C13")]
    public void A_glued_number_keeps_the_disguised_words_last_letter(string raw, string expected)
        => Assert.Equal(expected, ChannelDisplayName.Clean(raw));

    [Theory]
    [InlineData("L0 QUE LA VIDA ME ROBO", "LO QUE LA VIDA ME ROBO")]
    [InlineData("Y0 SOY BETTY", "YO SOY BETTY")]
    [InlineData("N0 HD", "NO · HD")]
    public void A_two_letter_word_ending_in_0_ends_in_O(string raw, string expected)
        => Assert.Equal(expected, ChannelDisplayName.Clean(raw));

    [Theory]
    [InlineData("E$PN EXTRA1", "ESPN EXTRA1")]
    [InlineData("E$PN DEPORTES1", "ESPN DEPORTES1")]
    [InlineData("E$PN PREMIUM13", "ESPN PREMIUM13")]
    [InlineData("MOVI$TAR1", "MOVISTAR1")]
    [InlineData("ANT€NA3", "ANTENA3")]
    [InlineData("D!SNEY1", "DISNEY1")]
    [InlineData("MEG4", "MEG4")]
    [InlineData("$KY1", "SKY1")]
    [InlineData("\u20acURO1", "EURO1")]
    [InlineData("$ON1", "SON1")]
    public void A_symbol_disguise_leaves_a_glued_number_alone(string raw, string expected)
        => Assert.Equal(expected, ChannelDisplayName.Clean(raw));

    [Theory]
    [InlineData("0N.TV", "ON TV")]
    [InlineData("3L.TRECE", "EL TRECE")]
    [InlineData("T.NT SPORTS", "TNT SPORTS")]
    public void A_two_letter_word_spelled_with_a_digit_keeps_its_dot(string raw, string expected)
        => Assert.Equal(expected, ChannelDisplayName.Clean(raw));

    [Theory]
    [InlineData("TNT®SPORTS", "TNT SPORTS")]
    [InlineData("FOX®SPORTS", "FOX SPORTS")]
    [InlineData("TV3®HD", "TV3 · HD")]
    [InlineData("ESPN 1®HD", "ESPN 1 · HD")]
    [InlineData("$P0®TS", "SPORTS")]
    public void A_registered_mark_between_plain_words_only_joins_them(string raw, string expected)
        => Assert.Equal(expected, ChannelDisplayName.Clean(raw));

    [Theory]
    [InlineData("É.TV", "ETV")]
    [InlineData("ESPAÑ@L", "ESPANAL")]
    public void Accented_letters_count_as_letters(string raw, string expected)
        => Assert.Equal(expected, ChannelDisplayName.Clean(raw));
}
