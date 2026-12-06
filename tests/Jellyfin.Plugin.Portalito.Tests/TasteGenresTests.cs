using Jellyfin.Plugin.Portalito.Catalog;
using Jellyfin.Plugin.Portalito.Metadata;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public sealed class TasteGenresTests
{
    [Theory]
    [InlineData("Action & Adventure", "Acción,Aventura")]
    [InlineData("Sci-Fi & Fantasy", "Ciencia ficción,Fantasía")]
    [InlineData("Science Fiction", "Ciencia ficción")]
    [InlineData("Romance", "Romance")]
    [InlineData("Drama", "Drama")]
    public void TMDB_genres_become_the_labels_the_libraries_carry(string tmdb, string expected)
        => Assert.Equal(expected, string.Join(',', TmdbClient.TasteGenres(tmdb).Select(GenreLabels.ToSpanish)));
}
